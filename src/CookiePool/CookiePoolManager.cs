using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BililiveRecorder.Core;
using BililiveRecorder.Core.Config.V3;
using Serilog;

namespace BililiveRecorder.CookiePool;

public sealed class CookieAccount
{
    public long Uid { get; set; }
    public string Cookie { get; set; } = string.Empty;
    public string Uname { get; set; } = string.Empty;
    public string? Note { get; set; }
    public DateTime AddedAt { get; set; }
    public DateTime? LastUsedAt { get; set; }
    public DateTime? RiskAt { get; set; }
    public int RiskCount { get; set; }
    public DateTime? CooldownUntil { get; set; }
    public bool Invalid { get; set; }
    public string? LastError { get; set; }
    public DateTime? LastCheckAt { get; set; }
    public string? LastCheckMessage { get; set; }
    public bool Enabled { get; set; } = true;
}

public sealed class PoolEvent
{
    public DateTime Time { get; set; }
    public string Type { get; set; } = string.Empty;
    public long? FromUid { get; set; }
    public long? ToUid { get; set; }
    public string Message { get; set; } = string.Empty;
}

public sealed class CookiePoolState
{
    public int Version { get; set; } = 1;
    public long ActiveUid { get; set; }
    public List<CookieAccount> Accounts { get; set; } = new();
    public List<PoolEvent> Events { get; set; } = new();
}

public sealed class ImportResult
{
    public long Uid { get; set; }
    public string Action { get; set; } = string.Empty;
    public bool Ok { get; set; } = true;
    public string Message { get; set; } = string.Empty;
    public string Uname { get; set; } = string.Empty;
}

public sealed class AccountView
{
    public long Uid { get; set; }
    public string Uname { get; set; } = string.Empty;
    public string? Note { get; set; }
    public bool Active { get; set; }
    public string Status { get; set; } = "ok";
    public string StatusText { get; set; } = "正常";
    public bool Invalid { get; set; }
    public int RiskCount { get; set; }
    public long? CooldownRemainingSeconds { get; set; }
    public string CookiePreview { get; set; } = string.Empty;
    public string? LastError { get; set; }
    public string? LastCheckMessage { get; set; }
    public DateTime AddedAt { get; set; }
    public DateTime? LastUsedAt { get; set; }
    public DateTime? LastCheckAt { get; set; }
}

public sealed class EventView
{
    public DateTime Time { get; set; }
    public string Type { get; set; } = string.Empty;
    public long? FromUid { get; set; }
    public long? ToUid { get; set; }
    public string Message { get; set; } = string.Empty;
}

public sealed class TestResultView
{
    public long Uid { get; set; }
    public bool Ok { get; set; }
    public int? Code { get; set; }
    public string Message { get; set; } = string.Empty;
    public string Uname { get; set; } = string.Empty;
}

public sealed class ApiResult
{
    public bool Ok { get; set; } = true;
    public string? Message { get; set; }
    public long ActiveUid { get; set; }
    public List<AccountView> Accounts { get; set; } = new();
    public List<EventView> Events { get; set; } = new();
    public List<ImportResult>? ImportResults { get; set; }
    public TestResultView? TestResult { get; set; }
    public List<object>? Rooms { get; set; }
    public object? Stats { get; set; }
}

internal sealed class CookieCheckResult
{
    public bool Ok { get; set; }
    public int? Code { get; set; }
    public string Message { get; set; } = string.Empty;
    public int RawCode { get; set; }
    public int Kind { get; set; }
    public long Uid { get; set; }
    public string Uname { get; set; } = string.Empty;
}

public static class CookiePoolManager
{
    private static readonly Serilog.ILogger Logger = Serilog.Log.ForContext("SourceContext", "BililiveRecorder.CookiePool");

    private static readonly object Gate = new();

    private static readonly Regex UidRegex = new(@"DedeUserID=(\d+)", RegexOptions.Compiled);

    private static readonly JsonSerializerOptions FileJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static readonly JsonSerializerOptions ApiJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private const string PoolFileName = "cookie-pool.json";
    private const int MaxEvents = 30;
    private static readonly TimeSpan SwitchGracePeriod = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan DanmakuCheckThrottle = TimeSpan.FromSeconds(30);

    private static CookiePoolState? _state;
    private static string? _poolPath;
    private static GlobalConfig? _config;
    private static IRecorder? _recorder;
    private static Timer? _probeTimer;

    private static int _refreshRunning;
    private static int _refreshRequested;
    private static DateTime _lastSwitchUtc = DateTime.MinValue;
    private static long _switchTargetUid;
    private static DateTime _lastDanmakuCheckUtc = DateTime.MinValue;
    private static long _pendingDanmakuUid;
    private static DateTime _pendingDanmakuStartUtc = DateTime.MinValue;
    private static int _namesChecked;
    private static DateTime _apiWindowStart = DateTime.MinValue;
    private static int _apiOkCount;
    private static int _broadFailCount;
    private static int _authFailCount;
    private static int _streamFailCount;
    private static int _criticalOkStreak;
    private const int ApiFailureWindowSeconds = 20;
    private const int ApiFailureThreshold = 5;
    private const int ApiFailurePercent = 70;
    private const int StreamFailureThreshold = 2;
    private const int CriticalSuccessStreakToClear = 5;

    // 探活线程：分阶段定时用不同 Cookie 探测 B 站关键接口，决定是否自动切换 / 自动恢复

    private static int _probeRunning;
    private static DateTime _lastRecoveryProbeUtc = DateTime.MinValue;
    private static DateTime _lastStandbyVerifyUtc = DateTime.MinValue;
    private static bool _danmuInfoDown;
    private static DateTime _danmuInfoDownUntil = DateTime.MinValue;
    private static int _danmuFallbackNext; // 非 0 = 下一次 DanmakuClient.ConnectAsync 的 getDanmakuServer 直接走 getConf 兜底
    private static int _roomInfoResolved;
    private static DateTime _roomInfoResolvedAtUtc;
    // 批量开播状态缓存: roomId -> (liveStatus, title, uid, uname, area, fetchedAt)
    private static readonly Dictionary<int, StatusEntry> _statusCache = new();
    private static readonly Dictionary<long, int> _uidToRoom = new();
    private static DateTime _statusFetchUtc = DateTime.MinValue;
    private static int _statusFetchRunning;
    private static DateTime _statusBackoffUntilUtc = DateTime.MinValue;
    // 设为 0 时，房间状态/弹幕服务器等免登录接口不携带 Cookie（更少暴露登录态，默认携带与原版一致）
    private static readonly bool UseCookieForBatch = Environment.GetEnvironmentVariable("COOKIEPOOL_BATCH_NO_COOKIE") != "1";

    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(8),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(10),
        };
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9");
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/132.0.0.0 Safari/537.36 Edg/132.0.0.0");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Origin", "https://live.bilibili.com");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Referer", "https://live.bilibili.com/");
        return client;
    }

    private static TimeSpan GetResponseGracePeriod()
    {
        var timeout = _config?.TimingApiTimeout ?? 10000u;
        return TimeSpan.FromMilliseconds(Math.Min(60000, Math.Max(5000, timeout / 2 + 1000u)));
    }

    private static string GetPoolPath(GlobalConfig config)
    {
        var dir = string.IsNullOrWhiteSpace(config.WorkDirectory) ? AppContext.BaseDirectory : config.WorkDirectory;
        return Path.Combine(dir, PoolFileName);
    }

    /// <summary>
    /// 由 Web 层在启动时调用，注入配置与录制器引用（录制器用于切换 Cookie 后立即刷新房间）。
    /// </summary>
    public static void Init(GlobalConfig config, IRecorder? recorder)
    {
        if (config == null)
        {
            return;
        }
        lock (Gate)
        {
            _config = config;
            if (recorder != null)
            {
                _recorder = recorder;
            }
            EnsureLoadedLocked(config);
            StartProbeTimerLocked();
        }
        if (Volatile.Read(ref _namesChecked) == 0)
        {
            _ = Task.Run(FillMissingNamesAsync);
        }
    }

    private static async Task FillMissingNamesAsync()
    {
        if (Interlocked.Exchange(ref _namesChecked, 1) == 1)
        {
            return;
        }
        try
        {
            var list = new List<(long Uid, string Cookie)>();
            lock (Gate)
            {
                if (_state == null)
                {
                    return;
                }
                foreach (var a in _state.Accounts)
                {
                    if (string.IsNullOrEmpty(a.Uname) && !a.Invalid && a.Enabled)
                    {
                        list.Add((a.Uid, a.Cookie));
                    }
                }
            }
            foreach (var item in list.Take(5))
            {
                var check = await CheckCookieAsync(item.Cookie).ConfigureAwait(false);
                lock (Gate)
                {
                    var acc = _state?.Accounts.FirstOrDefault(a => a.Uid == item.Uid);
                    if (acc == null || acc.Cookie != item.Cookie)
                    {
                        continue;
                    }
                    acc.LastCheckAt = DateTime.Now;
                    acc.LastCheckMessage = check.Message;
                    if (check.Ok)
                    {
                        if (!string.IsNullOrEmpty(check.Uname))
                        {
                            acc.Uname = check.Uname;
                        }
                        acc.Invalid = false;
                    }
                    else if (check.Code == -101)
                    {
                        acc.Invalid = true;
                        acc.LastError = check.Message;
                    }
                    SaveLocked();
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "初始化时校验 Cookie 昵称失败");
        }
    }

    /// <summary>
    /// 供 HttpApiClient 使用：永远返回 Cookie 池中当前激活账号的 Cookie。
    /// 若池为空则回退到配置文件中的 Cookie。
    /// </summary>
    public static string GetActiveCookieForHttp(GlobalConfig config)
    {
        try
        {
            Init(config, null);
            lock (Gate)
            {
                if (_state == null)
                {
                    return config.Cookie ?? string.Empty;
                }
                if (_state.Accounts.Count == 0)
                {
                    // 池里没有任何账号（例如旧配置中的 Cookie 无法解析出 UID），保持旧行为
                    return config.Cookie ?? string.Empty;
                }
                var active = _state.Accounts.FirstOrDefault(a => a.Uid == _state.ActiveUid);
                if (active == null)
                {
                    active = _state.Accounts.FirstOrDefault(a => a.Enabled && !a.Invalid) ?? _state.Accounts.FirstOrDefault();
                    if (active != null)
                    {
                        _state.ActiveUid = active.Uid;
                        active.LastUsedAt = DateTime.Now;
                        SaveLocked();
                    }
                }
                return active?.Cookie ?? string.Empty;
            }
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "读取 Cookie 池时出错，回退到配置文件中的 Cookie");
            return config.Cookie ?? string.Empty;
        }
    }

    private static void EnsureLoadedLocked(GlobalConfig config)
    {
        var path = GetPoolPath(config);
        if (_state != null && string.Equals(_poolPath, path, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        _poolPath = path;
        _state = null;

        if (File.Exists(path))
        {
            try
            {
                var json = File.ReadAllText(path, Encoding.UTF8);
                var loaded = JsonSerializer.Deserialize<CookiePoolState>(json, FileJson);
                if (loaded != null)
                {
                    loaded.Accounts ??= new List<CookieAccount>();
                    loaded.Events ??= new List<PoolEvent>();
                    _state = loaded;
                    Logger.Information("已从 {Path} 加载 Cookie 池：{Count} 个账号，当前 UID {ActiveUid}", path, loaded.Accounts.Count, loaded.ActiveUid);
                }
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "读取 Cookie 池文件 {Path} 失败，将尝试从配置文件初始化", path);
            }
        }

        if (_state == null)
        {
            _state = new CookiePoolState();
            var cookie = NormalizeCookie(config.Cookie ?? string.Empty);
            var uid = TryParseUid(cookie);
            if (uid > 0)
            {
                _state.Accounts.Add(new CookieAccount
                {
                    Uid = uid,
                    Cookie = cookie,
                    Uname = string.Empty,
                    AddedAt = DateTime.Now,
                    LastUsedAt = DateTime.Now,
                });
                _state.ActiveUid = uid;
                SaveLocked();
                Logger.Information("已从配置文件初始化 Cookie 池：UID {Uid}", uid);
            }
        }

        // 修正激活账号
        if (_state == null)
        {
            return;
        }
        var current = _state.Accounts.FirstOrDefault(a => a.Uid == _state.ActiveUid);
        if (current == null)
        {
            var replacement = PickInitialAccountLocked();
            _state.ActiveUid = replacement?.Uid ?? 0;
            if (replacement != null)
            {
                replacement.LastUsedAt = DateTime.Now;
            }
            SaveLocked();
        }
    }

    private static CookieAccount? PickInitialAccountLocked()
    {
        if (_state == null)
        {
            return null;
        }
        var now = DateTime.Now;
        var enabled = _state.Accounts.Where(a => a.Enabled).ToList();
        return enabled
                   .Where(a => !a.Invalid && !IsCoolingDown(a, now))
                   .OrderBy(a => a.RiskCount)
                   .ThenBy(a => a.AddedAt)
                   .FirstOrDefault()
               ?? enabled
                   .Where(a => !a.Invalid)
                   .OrderBy(a => a.CooldownUntil ?? DateTime.MinValue)
                   .FirstOrDefault()
               ?? enabled.FirstOrDefault();
    }

    private static bool IsCoolingDown(CookieAccount a, DateTime now)
    {
        return a.RiskAt.HasValue && a.CooldownUntil.HasValue && a.CooldownUntil.Value > now;
    }

    private static bool IsAvailable(CookieAccount a, DateTime now)
    {
        if (a.Enabled == false || a.Invalid)
        {
            return false;
        }
        if (a.RiskAt.HasValue)
        {
            if (!a.CooldownUntil.HasValue)
            {
                return false;
            }
            if (a.CooldownUntil.Value > now)
            {
                return false;
            }
        }
        return true;
    }

    private static string NormalizeCookie(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return string.Empty;
        }
        var s = input.Trim();
        if (s.StartsWith("cookie:", StringComparison.OrdinalIgnoreCase))
        {
            s = s.Substring("cookie:".Length).Trim();
        }
        // 去掉首尾引号
        if (s.Length >= 2 && ((s[0] == '"' && s[^1] == '"') || (s[0] == '\'' && s[^1] == '\'')))
        {
            s = s.Substring(1, s.Length - 2).Trim();
        }
        // Cookie 头不能包含换行
        s = s.Replace("\r", " ").Replace("\n", " ");
        return s.Trim();
    }

    private static long TryParseUid(string cookie)
    {
        if (string.IsNullOrEmpty(cookie))
        {
            return 0;
        }
        var m = UidRegex.Match(cookie);
        if (m.Success && long.TryParse(m.Groups[1].Value, out var uid) && uid > 0)
        {
            return uid;
        }
        return 0;
    }

    private static string MakePreview(string cookie)
    {
        if (string.IsNullOrEmpty(cookie))
        {
            return string.Empty;
        }
        var m = Regex.Match(cookie, @"SESSDATA=([^;]+)");
        if (m.Success)
        {
            var v = m.Groups[1].Value;
            var head = v.Length > 8 ? v.Substring(0, 8) : v;
            var tail = v.Length > 4 ? v.Substring(v.Length - 4) : string.Empty;
            return $"SESSDATA={head}…{tail}（总长 {cookie.Length}）";
        }
        return cookie.Length > 24 ? cookie.Substring(0, 24) + "…" : cookie;
    }

    private static void SaveLocked()
    {
        if (_state == null || string.IsNullOrEmpty(_poolPath))
        {
            return;
        }
        try
        {
            var dir = Path.GetDirectoryName(_poolPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }
            var json = JsonSerializer.Serialize(_state, FileJson);
            var tmp = _poolPath + ".tmp";
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            File.Move(tmp, _poolPath, overwrite: true);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "保存 Cookie 池文件失败：{Path}", _poolPath);
        }
    }

    private static void AddEventLocked(string type, long? fromUid, long? toUid, string message)
    {
        if (_state == null)
        {
            return;
        }
        _state.Events.Add(new PoolEvent
        {
            Time = DateTime.Now,
            Type = type,
            FromUid = fromUid,
            ToUid = toUid,
            Message = message,
        });
        if (_state.Events.Count > MaxEvents)
        {
            _state.Events.RemoveRange(0, _state.Events.Count - MaxEvents);
        }
    }

    private static ApiResult BuildResultLocked(string? message = null)
    {
        var result = new ApiResult
        {
            Ok = true,
            Message = message,
        };
        if (_state == null)
        {
            return result;
        }
        var now = DateTime.Now;
        result.ActiveUid = _state.ActiveUid;
        foreach (var a in _state.Accounts)
        {
            var view = new AccountView
            {
                Uid = a.Uid,
                Uname = a.Uname ?? string.Empty,
                Note = a.Note,
                Active = a.Uid == _state.ActiveUid,
                Invalid = a.Invalid,
                RiskCount = a.RiskCount,
                CookiePreview = MakePreview(a.Cookie),
                LastError = a.LastError,
                LastCheckMessage = a.LastCheckMessage,
                AddedAt = a.AddedAt,
                LastUsedAt = a.LastUsedAt,
                LastCheckAt = a.LastCheckAt,
            };
            if (a.Invalid)
            {
                view.Status = "invalid";
                view.StatusText = "Cookie 已失效，需重新导入";
            }
            else if (a.RiskAt.HasValue && a.CooldownUntil.HasValue && a.CooldownUntil.Value > now)
            {
                view.Status = "risk";
                var remain = a.CooldownUntil.Value - now;
                view.CooldownRemainingSeconds = (long)Math.Ceiling(remain.TotalSeconds);
                view.StatusText = $"风控冷却中（剩余 {FormatDuration(remain)}）";
            }
            else if (a.RiskAt.HasValue)
            {
                view.Status = "risk";
                view.StatusText = "风控冷却已结束，等待自动检测";
            }
            else
            {
                view.Status = "ok";
                view.StatusText = "正常";
            }
            result.Accounts.Add(view);
        }
        foreach (var e in _state.Events.AsEnumerable().Reverse())
        {
            result.Events.Add(new EventView
            {
                Time = e.Time,
                Type = e.Type,
                FromUid = e.FromUid,
                ToUid = e.ToUid,
                Message = e.Message,
            });
        }
        return result;
    }

    private static string FormatDuration(TimeSpan t)
    {
        if (t.TotalHours >= 1)
        {
            return $"{(int)t.TotalHours} 小时 {t.Minutes} 分";
        }
        if (t.TotalMinutes >= 1)
        {
            return $"{(int)t.TotalMinutes} 分 {t.Seconds} 秒";
        }
        return $"{Math.Max(0, t.Seconds)} 秒";
    }

    public static ApiResult GetState()
    {
        lock (Gate)
        {
            return BuildResultLocked();
        }
    }

    // ---------------------------------------------------------------------
    // 导入
    // ---------------------------------------------------------------------

    public static async Task<ApiResult> ImportCookiesAsync(string text)
    {
        var results = new List<ImportResult>();
        var lines = (text ?? string.Empty)
            .Replace("\r\n", "\n")
            .Replace('\r', '\n')
            .Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith("#", StringComparison.Ordinal))
            .ToList();

        if (lines.Count == 0)
        {
            return new ApiResult { Ok = false, Message = "请粘贴 Cookie" };
        }

        // 同一批里相同 UID 只保留最后一条
        var parsed = new List<(string RawCookie, long Uid)>();
        foreach (var line in lines)
        {
            var raw = NormalizeCookie(line);
            if (raw.Length == 0)
            {
                continue;
            }
            parsed.Add((raw, TryParseUid(raw)));
        }

        // 预先做一次去重（按行去重），未解析出 UID 的保留待接口解析
        foreach (var item in parsed)
        {
            var cookie = item.RawCookie;
            var uid = item.Uid;
            CookieCheckResult? check = null;
            try
            {
                // 优先用 getDanmuInfo 探活（弹幕鉴权是否可用），失败再退回 get_user_info
                check = await CheckAccountRiskAsync(cookie).ConfigureAwait(false);
                if (!check.Ok && check.Code != -101 && check.Code != -352)
                {
                    var fallback = await CheckCookieAsync(cookie).ConfigureAwait(false);
                    if (fallback.Ok)
                    {
                        check = fallback;
                    }
                }
            }
            catch (Exception ex)
            {
                check = new CookieCheckResult { Ok = false, Message = "校验失败：" + ex.Message };
            }
            if (uid <= 0 && check.Ok && check.Uid > 0)
            {
                uid = check.Uid;
                if (TryParseUid(cookie) <= 0)
                {
                    cookie = cookie.TrimEnd(';', ' ') + "; DedeUserID=" + uid;
                }
            }
            if (uid <= 0)
            {
                results.Add(new ImportResult
                {
                    Uid = 0,
                    Action = "error",
                    Ok = false,
                    Message = "无法从 Cookie 中解析出 DedeUserID（且接口校验未通过：" + check.Message + "）",
                });
                continue;
            }
            if (check == null)
            {
                check = new CookieCheckResult { Ok = false, Message = "未校验" };
            }

            var action = "added";
            bool needApply = false;
            string activeCookie = string.Empty;
            lock (Gate)
            {
                if (_state == null || _config == null)
                {
                    results.Add(new ImportResult { Uid = uid, Action = "error", Ok = false, Message = "Cookie 池尚未初始化" });
                    continue;
                }
                var existing = _state.Accounts.FirstOrDefault(a => a.Uid == uid);
                if (existing != null)
                {
                    action = "updated";
                    existing.Cookie = cookie;
                    existing.RiskAt = null;
                    existing.CooldownUntil = null;
                    existing.RiskCount = 0;
                    existing.Invalid = check.Code == -101;
                    existing.LastCheckAt = DateTime.Now;
                    existing.LastCheckMessage = check.Message;
                    if (check.Kind == 1)
                    {
                        // 重新导入的 Cookie 探活仍然 -352：先标记风控
                        existing.RiskAt = DateTime.Now;
                        existing.CooldownUntil = DateTime.Now.AddMinutes(2);
                        existing.LastError = check.Message;
                    }
                    else
                    {
                        existing.LastError = null;
                    }
                    if (check.Ok && !string.IsNullOrEmpty(check.Uname))
                    {
                        existing.Uname = check.Uname;
                    }
                }
                else
                {
                    var acc = new CookieAccount
                    {
                        Uid = uid,
                        Cookie = cookie,
                        Uname = check.Uname ?? string.Empty,
                        AddedAt = DateTime.Now,
                        Invalid = check.Code == -101,
                        LastCheckAt = DateTime.Now,
                        LastCheckMessage = check.Message,
                    };
                    if (check.Kind == 1)
                    {
                        // getDanmuInfo 直接返回 -352（或带 Gaia 校验）：导入时先标记风控，避免立刻拿去录又撞墙
                        acc.RiskAt = DateTime.Now;
                        acc.CooldownUntil = DateTime.Now.AddMinutes(2);
                        acc.LastError = check.Message;
                    }
                    _state.Accounts.Add(acc);
                    existing = acc;
                }

                var now = DateTime.Now;
                var activeAcc = _state.Accounts.FirstOrDefault(a => a.Uid == _state.ActiveUid);
                bool activeMissing = activeAcc == null;
                bool activeUnavailable = activeAcc != null && !IsAvailable(activeAcc, now);
                bool canUseImported = IsAvailable(existing, now);
                bool switchToImported = activeMissing
                    || _state.ActiveUid == uid
                    || (activeUnavailable && canUseImported);

                if (switchToImported)
                {
                    if (_state.ActiveUid != uid)
                    {
                        long prev = _state.ActiveUid;
                        string prevName = activeAcc?.Uname ?? string.Empty;
                        AddEventLocked("auto-switch", prev, uid, $"导入新的可用账号，自动切换：{prev} → {uid}");
                        Logger.Information("导入新的 Cookie 时当前账号不可用，自动切换：{OldUid}({OldName}) → {NewUid}({NewName})", prev, prevName, uid, existing.Uname);
                    }
                    _state.ActiveUid = uid;
                    _lastSwitchUtc = DateTime.UtcNow;
                    ResetApiStatsLocked();
                    needApply = true;
                    existing.LastUsedAt = now;
                    activeCookie = existing.Cookie;
                }
                else
                {
                    activeCookie = activeAcc?.Cookie ?? string.Empty;
                }
                AddEventLocked(action == "added" ? "import-added" : "import-updated", null, uid,
                    action == "added" ? $"新增账号 {uid}（{existing.Uname}）" : $"覆盖账号 {uid}（{existing.Uname}）的 Cookie");
                SaveLocked();
            }

            results.Add(new ImportResult
            {
                Uid = uid,
                Action = action,
                Ok = true,
                Uname = check.Uname ?? string.Empty,
                Message = (action == "added" ? "新增成功" : "已覆盖原有账号") + (check.Ok ? "" : "；但校验未通过：" + check.Message),
            });

            if (needApply)
            {
                ApplyCookieToConfig(activeCookie);
                TriggerRefreshRooms("导入 Cookie");
            }
        }

        Logger.Information("导入 Cookie 完成：{Summary}", string.Join("；", results.Select(r => $"UID {r.Uid} {r.Action} {r.Message}")));

        lock (Gate)
        {
            var added = results.Count(r => r.Ok && r.Action == "added");
            var updated = results.Count(r => r.Ok && r.Action == "updated");
            var failed = results.Count(r => !r.Ok);
            var msg = $"导入完成：新增 {added} 个，覆盖 {updated} 个" + (failed > 0 ? $"，失败 {failed} 个" : "");
            var res = BuildResultLocked(msg);
            res.Ok = failed == 0;
            res.ImportResults = results;
            return res;
        }
    }

    // ---------------------------------------------------------------------
    // 手动操作
    // ---------------------------------------------------------------------

    public static ApiResult Activate(long uid)
    {
        string cookie;
        string oldName;
        string newName;
        long oldUid;
        lock (Gate)
        {
            if (_state == null)
            {
                return new ApiResult { Ok = false, Message = "Cookie 池尚未初始化" };
            }
            var acc = _state.Accounts.FirstOrDefault(a => a.Uid == uid);
            if (acc == null)
            {
                return new ApiResult { Ok = false, Message = $"未找到 UID {uid} 的账号" };
            }
            oldUid = _state.ActiveUid;
            oldName = _state.Accounts.FirstOrDefault(a => a.Uid == oldUid)?.Uname ?? string.Empty;
            newName = acc.Uname;
            _state.ActiveUid = uid;
            acc.LastUsedAt = DateTime.Now;
            acc.Invalid = false;
            acc.RiskAt = null;
            acc.CooldownUntil = null;
            acc.RiskCount = 0;
            acc.LastError = null;
            cookie = acc.Cookie;
            _lastSwitchUtc = DateTime.UtcNow;
            ResetApiStatsLocked();
            AddEventLocked("manual-switch", oldUid, uid, $"手动切换当前账号：{oldUid} → {uid}");
            SaveLocked();
        }
        Logger.Information("已手动切换 Cookie：{OldUid}({OldName}) → {NewUid}({NewName})", oldUid, oldName, uid, newName);
        ApplyCookieToConfig(cookie);
        TriggerRefreshRooms("手动切换 Cookie");
        lock (Gate)
        {
            return BuildResultLocked($"已切换到 UID {uid}");
        }
    }

    public static ApiResult Delete(long uid)
    {
        bool wasActive = false;
        bool hasReplacement = false;
        string replacementCookie = string.Empty;
        lock (Gate)
        {
            if (_state == null)
            {
                return new ApiResult { Ok = false, Message = "Cookie 池尚未初始化" };
            }
            var acc = _state.Accounts.FirstOrDefault(a => a.Uid == uid);
            if (acc == null)
            {
                return new ApiResult { Ok = false, Message = $"未找到 UID {uid} 的账号" };
            }
            wasActive = _state.ActiveUid == uid;
            _state.Accounts.Remove(acc);
            AddEventLocked("delete", uid, null, $"删除账号 {uid}（{acc.Uname}）");
            if (wasActive)
            {
                var replacement = PickInitialAccountLocked();
                _state.ActiveUid = replacement?.Uid ?? 0;
                _lastSwitchUtc = DateTime.UtcNow;
                ResetApiStatsLocked();
                if (replacement != null)
                {
                    replacement.LastUsedAt = DateTime.Now;
                    hasReplacement = true;
                    replacementCookie = replacement.Cookie;
                    AddEventLocked("auto-switch", uid, replacement.Uid, $"当前账号被删除，自动切换到 {replacement.Uid}（{replacement.Uname}）");
                }
            }
            SaveLocked();
        }
        if (wasActive)
        {
            ApplyCookieToConfig(hasReplacement ? replacementCookie : string.Empty);
            TriggerRefreshRooms("删除当前 Cookie 账号");
        }
        lock (Gate)
        {
            return BuildResultLocked($"已删除 UID {uid}");
        }
    }

    public static async Task<ApiResult> TestAsync(long uid)
    {
        string cookie;
        string oldCheckKey;
        lock (Gate)
        {
            if (_state == null)
            {
                return new ApiResult { Ok = false, Message = "Cookie 池尚未初始化" };
            }
            var acc = _state.Accounts.FirstOrDefault(a => a.Uid == uid);
            if (acc == null)
            {
                return new ApiResult { Ok = false, Message = $"未找到 UID {uid} 的账号" };
            }
            cookie = acc.Cookie;
            oldCheckKey = acc.Cookie;
        }
        var check = await CheckAccountRiskAsync(cookie).ConfigureAwait(false);
        if (!check.Ok && check.Code != -101 && check.Code != -352)
        {
            var fallback = await CheckCookieAsync(cookie).ConfigureAwait(false);
            if (fallback.Ok)
            {
                check = fallback;
            }
        }
        bool recovered = false;
        lock (Gate)
        {
            var acc = _state?.Accounts.FirstOrDefault(a => a.Uid == uid);
            if (acc != null && acc.Cookie == oldCheckKey)
            {
                acc.LastCheckAt = DateTime.Now;
                acc.LastCheckMessage = check.Message;
                if (check.Ok)
                {
                    acc.Uname = string.IsNullOrEmpty(check.Uname) ? acc.Uname : check.Uname;
                    acc.Invalid = false;
                    acc.RiskAt = null;
                    acc.CooldownUntil = null;
                    acc.RiskCount = 0;
                    acc.LastError = null;
                    if (_state != null && _state.ActiveUid == uid)
                    {
                        recovered = true;
                    }
                }
                else if (check.Code == -101)
                {
                    acc.Invalid = true;
                    acc.LastError = check.Message;
                }
                else if (check.Code == -352)
                {
                    acc.RiskAt = DateTime.Now;
                    acc.RiskCount = Math.Max(1, acc.RiskCount);
                    acc.CooldownUntil = DateTime.Now.AddMinutes(10);
                    acc.LastError = check.Message;
                }
                SaveLocked();
            }
        }
        if (recovered)
        {
            TriggerRefreshRooms("Cookie 测试恢复正常");
        }
        Logger.Information("手动测试 Cookie UID {Uid}：{Ok} {Message}", uid, check.Ok, check.Message);
        lock (Gate)
        {
            var res = BuildResultLocked(check.Ok ? $"UID {uid} 校验通过" : $"UID {uid} 校验未通过：{check.Message}");
            res.Ok = check.Ok;
            res.TestResult = new TestResultView
            {
                Uid = uid,
                Ok = check.Ok,
                Code = check.Code,
                Message = check.Message,
                Uname = check.Uname,
            };
            return res;
        }
    }

    // ---------------------------------------------------------------------
    // 风控 / 失效检测与自动切换
    // ---------------------------------------------------------------------

    private static void ResetApiStatsLocked()
    {
        _apiWindowStart = DateTime.MinValue;
        _apiOkCount = 0;
        _broadFailCount = 0;
        _authFailCount = 0;
        _streamFailCount = 0;
        _criticalOkStreak = 0;
    }

    private static bool IsStreamApiUrl(string? url)
    {
        return !string.IsNullOrEmpty(url) && url.IndexOf("getRoomPlayInfo", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static bool IsDanmakuApiUrl(string? url)
    {
        return !string.IsNullOrEmpty(url) && url.IndexOf("getDanmakuInfo", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static bool IsCriticalApiUrl(string? url)
    {
        return IsDanmakuApiUrl(url) || IsStreamApiUrl(url);
    }

    /// <summary>
    /// 由 HttpApiClient 的每个 API 响应调用。
    /// 不会因为单次 -352 就立刻标记风控（B 站个别接口/个别房间偶发 -352 很常见）：
    ///  · 20 秒窗口内至少 10 次失败且失败占比 ≥ 70%，或
    ///  · 取流接口 getRoomPlayInfo 连续 2 次失败
    /// 才判定当前 Cookie 被风控/失效并触发自动切换。
    /// </summary>
    public static void AnalyzeApiResponse(long uid, string body, string? url)
    {
        try
        {
            if (uid <= 0 || string.IsNullOrEmpty(body))
            {
                return;
            }
            int kind;
            if (body.Contains("\"code\":-352", StringComparison.Ordinal) || body.Contains("\"code\": -352", StringComparison.Ordinal))
            {
                kind = 1;
            }
            else if (body.Contains("\"code\":-101", StringComparison.Ordinal) || body.Contains("\"code\": -101", StringComparison.Ordinal))
            {
                kind = 2;
            }
            else if (body.TrimStart().StartsWith("{\"code\":0", StringComparison.Ordinal))
            {
                kind = 3;
            }
            else
            {
                return;
            }

            bool clear = false;

            lock (Gate)
            {
                if (_state == null || _state.ActiveUid != uid)
                {
                    return;
                }
                if (DateTime.UtcNow - _lastSwitchUtc < GetResponseGracePeriod())
                {
                    // 刚切换过 Cookie，这可能是旧 Cookie 的并发在途响应，忽略
                    return;
                }
                var acc = _state.Accounts.FirstOrDefault(a => a.Uid == uid);
                if (acc == null)
                {
                    return;
                }
                var now = DateTime.Now;
                if (_apiWindowStart == DateTime.MinValue || (now - _apiWindowStart).TotalSeconds > ApiFailureWindowSeconds)
                {
                    _apiWindowStart = now;
                    _apiOkCount = 0;
                    _broadFailCount = 0;
                    _authFailCount = 0;
                    _streamFailCount = 0;
                }
                if (kind == 3)
                {
                    _apiOkCount++;
                    if (IsCriticalApiUrl(url))
                    {
                        _criticalOkStreak++;
                    }
                    if (IsDanmakuApiUrl(url))
                    {
                        _danmuInfoDown = false;
                        _danmuInfoDownUntil = DateTime.MinValue;
                    }
                    if ((acc.RiskAt.HasValue || acc.Invalid) && _criticalOkStreak >= CriticalSuccessStreakToClear)
                    {
                        clear = true;
                    }
                }
                else
                {
                    bool isDanmaku = IsDanmakuApiUrl(url);
                    bool isStream = IsStreamApiUrl(url);
                    if (isDanmaku && kind == 1)
                    {
                        // getDanmuInfo 被 -352：通常是短时限流/风控。短时间内不再让大量房间继续撞它，
                        // 等 ws_recorder 走 getConf 兜底或冷却结束后再试。
                        _danmuInfoDown = true;
                        _danmuInfoDownUntil = DateTime.UtcNow.AddMinutes(3);
                    }
                    if (kind == 2)
                    {
                        _authFailCount++;
                    }
                    if (isStream)
                    {
                        _streamFailCount++;
                    }
                    if (!isDanmaku)
                    {
                        _broadFailCount++;
                    }
                    _criticalOkStreak = 0;
                }
            }

            if (clear)
            {
                ReportApiSuccess(uid);
            }
            // 注意：这里不再直接按“API 失败比例”标记风控或切换账号。
            // 原因：B 站 getDanmuInfo 对同一 IP/账号的调用频率极敏感（大量房间同时鉴权时整批返回 -352，
            // 但 gethistory / getConf / getRoomPlayInfo 等接口仍然正常）。这类限流不代表当前 Cookie
            // 不可用，盲目切换只会让多个 Cookie 一起被限流。真正的“当前账号不可用”由后台探活线程
            // 调用 getDanmuInfo 复核后判定（见 ProbeTickAsync / EvaluateRiskAsync）。
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "分析 API 响应时出错");
        }
    }

    // ---------------------------------------------------------------------
    // 取流 CDN 快速切换（一轮内换 host 重试，避免等 6 秒定时器）
    // ---------------------------------------------------------------------
    private sealed class StreamUrlInfo
    {
        public List<string> Urls { get; } = new();
        public int Index = -1;
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, StreamUrlInfo> StreamUrlMap = new();
    private static StreamUrlInfo? _lastStreamUrls;

    /// <summary>
    /// 由 FetchStreamUrlAsync 的补丁调用：根据选中的 StreamCandidate 计算出同一路流的所有 CDN 完整地址
    /// （非 mcdn 的优先，当前选中的排最前），注册到 RecordTaskBase.this 上，供 StartAsync 失败时轮换。
    /// </summary>
    public static void RegisterStreamUrlsForCandidate(object recordTask, object? selectedCandidate, string currentUrl)
    {
        try
        {
            if (recordTask == null || selectedCandidate == null)
            {
                return;
            }
            var urls = new List<string>();
            if (!string.IsNullOrEmpty(currentUrl))
            {
                urls.Add(currentUrl);
            }
            var t = selectedCandidate.GetType();
            var baseUrl = t.GetProperty("BaseUrl")?.GetValue(selectedCandidate) as string ?? string.Empty;
            var urlInfos = t.GetProperty("UrlInfos")?.GetValue(selectedCandidate);
            if (urlInfos is System.Collections.IEnumerable e)
            {
                foreach (var item in e)
                {
                    if (item == null)
                    {
                        continue;
                    }
                    var it = item.GetType();
                    var host = it.GetProperty("Host")?.GetValue(item) as string ?? string.Empty;
                    var extra = it.GetProperty("Extra")?.GetValue(item) as string ?? string.Empty;
                    if (string.IsNullOrEmpty(host) || host.Contains(".mcdn.", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    var url = ComposeUrl(host, baseUrl, extra);
                    if (!urls.Contains(url))
                    {
                        urls.Add(url);
                    }
                }
            }
            if (urls.Count > 1)
            {
                RegisterStreamUrls(recordTask, urls.ToArray());
            }
        }
        catch
        {
        }
    }

    private static string ExtractHostFromUrl(string url)
    {
        try
        {
            return new Uri(url).Host;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string ReplaceHostInUrl(string oldUrl, string newHost)
    {
        try
        {
            var uri = new Uri(oldUrl);
            var builder = new UriBuilder(uri) { Host = newHost };
            return builder.Uri.ToString();
        }
        catch
        {
            return oldUrl;
        }
    }

    /// <summary>供按 host 查找时使用：把 nextUrl 里的 host 换到 base url 上（保留原 host 前缀写法）。</summary>
    private static string ComposeUrl(string host, string baseUrl, string extra)
    {
        return host + baseUrl + extra;
    }

    /// <summary>
    /// 由 RecordTaskBase.StartAsync 在拿到直播流地址后调用：记录该任务可用的完整 CDN 地址列表
    /// （同一路流的多个 host，剔除 mcdn 后的候选，当前选中的排最前），后续失败时按顺序换。
    /// </summary>
    public static void RegisterStreamUrls(object recordTask, string[] urls)
    {
        try
        {
            var info = new StreamUrlInfo();
            foreach (var u in urls ?? Array.Empty<string>())
            {
                if (!string.IsNullOrEmpty(u) && !info.Urls.Contains(u))
                {
                    info.Urls.Add(u);
                }
            }
            info.Index = info.Urls.Count > 0 ? 0 : -1;
            StreamUrlMap.AddOrUpdate(recordTask, info);
            lock (Gate)
            {
                _lastStreamUrls = info;
            }
        }
        catch
        {
        }
    }

    private static int _fastRetryArmed;
    private static DateTime _fastRetryWindowUtc = DateTime.MinValue;
    private static int _fastRetryCount;

    /// <summary>由 Room 的启动录制 catch 调用：标记“刚失败，下一次重试可立即进行”。</summary>
    public static void NoteStreamFailure()
    {
        try
        {
            // 每次录制失败后允许一次立即重试（限流：60 秒内最多 3 次快速重试）
            Interlocked.Exchange(ref _fastRetryArmed, 1);
        }
        catch
        {
        }
    }

    /// <summary>由 Room.RestartAfterRecordTaskFailedAsync 的 Task.Delay 前调用：快速重试预算内返回 0，否则原样返回。</summary>
    public static int AdjustRetryDelay(int delay)
    {
        try
        {
            if (ConsumeFastRetry())
            {
                Logger.Information("取流失败后使用快速重试：跳过节流延迟");
                return 0;
            }
        }
        catch
        {
        }
        return delay;
    }

    /// <summary>由 RecordTaskBase.StartAsync 的重试点调用：若近期有失败标记且当天没重试过，返回 true 并消耗标记。</summary>
    public static bool ConsumeFastRetry()
    {
        try
        {
            var now = DateTime.UtcNow;
            if (now > _fastRetryWindowUtc)
            {
                _fastRetryWindowUtc = now.AddSeconds(60);
                _fastRetryCount = 0;
            }
            if (Interlocked.Exchange(ref _fastRetryArmed, 0) == 1 && _fastRetryCount < 3)
            {
                _fastRetryCount++;
                return true;
            }
        }
        catch
        {
        }
        return false;
    }

    /// <summary>是否还有未尝试的备选 CDN 地址。</summary>
    public static bool HasNextStreamUrl(object recordTask)
    {
        try
        {
            return StreamUrlMap.TryGetValue(recordTask, out var info) && info.Index + 1 < info.Urls.Count;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>按索引直接取某个候选地址（用于角标 i 的快速跳转，不改变当前索引）。</summary>
    public static string? GetStreamUrlAt(object recordTask, int index)
    {
        try
        {
            if (StreamUrlMap.TryGetValue(recordTask, out var info) && index >= 0 && index < info.Urls.Count)
            {
                return info.Urls[index];
            }
        }
        catch
        {
        }
        return null;
    }

    /// <summary>把当前索引推进到指定值（调用方已成功连上该地址后调用）。</summary>
    public static void SetStreamUrlIndex(object recordTask, int index)
    {
        try
        {
            if (StreamUrlMap.TryGetValue(recordTask, out var info))
            {
                info.Index = index;
            }
        }
        catch
        {
        }
    }

    /// <summary>
    /// 由 RecordTaskBase.StartAsync 的 catch 块调用：本次取流失败（超时、连接错误、5xx 等）时，
    /// 若还有其它 CDN 地址尚未尝试，则返回下一个完整地址让上层立即重试，
    /// 不必等原版 6 秒的定时重试。没有更多候选时返回 null。
    /// </summary>
    public static string? NextStreamUrl(object recordTask)
    {
        try
        {
            StreamUrlInfo? info = null;
            if (!StreamUrlMap.TryGetValue(recordTask, out info))
            {
                lock (Gate)
                {
                    info = _lastStreamUrls;
                }
            }
            if (info == null || info.Index + 1 >= info.Urls.Count)
            {
                return null;
            }
            info.Index++;
            return info.Urls[info.Index];
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 由 Room.CreateAndStartNewRecordTask 的 catch 块调用：判断启动录制时的异常是否为
    /// BilibiliApiResponseCodeNotZeroException 且 Code == -352（取流/弹幕接口被风控），
    /// 若是则上报取流失效（有备用账号就切换）。
    /// </summary>
    public static void ReportStreamFailureFromException(object ex)
    {
        try
        {
            if (ex == null)
            {
                return;
            }
            var codeProp = ex.GetType().GetProperty("Code");
            if (codeProp == null)
            {
                return;
            }
            var codeVal = codeProp.GetValue(ex);
            if (codeVal is int code && code == -352)
            {
                ReportStreamFailure("取流接口返回 -352（Cookie 校验失败/被风控）");
            }
            else if (codeVal is int code2 && code2 == -101)
            {
                ReportStreamFailure("取流接口返回 -101（Cookie 已失效/未登录）");
            }
        }
        catch
        {
        }
    }

    /// <summary>
    /// 取流接口（getRoomPlayInfo）在实际录制中连续返回 -352：该 Cookie 对本房间取流失效，
    /// 如果有其他可用账号则立即切换当前账号（不移除原账号的可用性，它可能只是对本房间/该接口被风控）。
    /// </summary>
    public static void ReportStreamFailure(string reason)
    {
        long uid;
        lock (Gate)
        {
            if (_state == null || _state.ActiveUid <= 0)
            {
                return;
            }
            uid = _state.ActiveUid;
        }
        ReportFailure(uid, invalid: false, string.IsNullOrEmpty(reason) ? "取流接口连续返回 -352（Cookie 校验失败/被风控）" : reason, fromApi: false, switchMode: "stream");
    }

    /// <summary>
    /// 直接上报某个 UID 的 Cookie 被风控/失效。
    /// 只有当它正好是当前激活账号时才会触发自动切换；旧 Cookie 的延迟响应不会误伤新账号。
    /// </summary>
    public static void ReportRiskControlByUid(long uid, string reason)
    {
        ReportFailure(uid, invalid: false, reason, fromApi: false);
    }

    /// <summary>
    /// 当前激活账号的弹幕/取流接口连续成功时，清除它的风控标记（用于单账号被风控后自动恢复的场景）。
    /// 非当前激活账号的成功响应不清除，避免旧 Cookie 的延迟响应导致状态来回抖动。
    /// </summary>
    private static void ReportApiSuccess(long uid)
    {
        lock (Gate)
        {
            if (_state == null || _state.ActiveUid != uid)
            {
                return;
            }
            if (DateTime.UtcNow - _lastSwitchUtc < GetResponseGracePeriod())
            {
                return;
            }
            _switchTargetUid = 0;
            var acc = _state.Accounts.FirstOrDefault(a => a.Uid == uid);
            if (acc == null)
            {
                return;
            }
            if (!acc.RiskAt.HasValue && !acc.Invalid && acc.LastError == null && acc.RiskCount == 0)
            {
                return;
            }
            acc.RiskAt = null;
            acc.CooldownUntil = null;
            acc.RiskCount = 0;
            acc.Invalid = false;
            acc.LastError = null;
            ResetApiStatsLocked();
            SaveLocked();
            Logger.Information("当前 Cookie UID {Uid} 的弹幕/取流接口连续请求成功，已恢复正常并清除风控标记", uid);
        }
    }

    private static void ReportFailure(long uid, bool invalid, string reason, bool fromApi, string switchMode = "auth")
    {
        bool switched = false;
        bool noAlternative = false;
        string? newCookie = null;
        long oldUid = 0;
        long newUid = 0;
        string oldName = string.Empty;
        string newName = string.Empty;

        lock (Gate)
        {
            if (_state == null || uid <= 0)
            {
                return;
            }
            var acc = _state.Accounts.FirstOrDefault(a => a.Uid == uid);
            if (acc == null)
            {
                return;
            }
            var now = DateTime.Now;
            bool isActive = _state.ActiveUid == uid;
            if (fromApi && isActive && _switchTargetUid != 0 && _switchTargetUid != uid && DateTime.UtcNow - _lastSwitchUtc < GetResponseGracePeriod())
            {
                // 刚切换到别的 Cookie，这可能是旧 Cookie 的并发在途请求，忽略
                return;
            }
            bool wasCooling = acc.RiskAt.HasValue && acc.CooldownUntil.HasValue && acc.CooldownUntil.Value > now;
            bool stateChanged = false;

            if (invalid)
            {
                if (!acc.Invalid)
                {
                    acc.Invalid = true;
                    acc.RiskAt = now;
                    acc.CooldownUntil = null;
                    acc.RiskCount++;
                    acc.LastError = reason;
                    stateChanged = true;
                    Logger.Warning("Cookie UID {Uid} 被标记为失效：{Reason}（累计 {Count} 次）", uid, reason, acc.RiskCount);
                }
            }
            else if (!wasCooling && !acc.Invalid)
            {
                acc.RiskAt = now;
                acc.LastError = reason;
                acc.RiskCount++;
                var minutes = Math.Min(180, 10 * Math.Pow(2, Math.Min(acc.RiskCount - 1, 4)));
                acc.CooldownUntil = now.AddMinutes(minutes);
                stateChanged = true;
                Logger.Warning("Cookie UID {Uid} 被标记为风控：{Reason}（累计 {Count} 次）", uid, reason, acc.RiskCount);
            }

            if (isActive)
            {
                // 当前账号不可用：尝试切换到下一个可用账号。
                // switchMode: "stream" = 仅切换到另一个账号（该 Cookie 对本房间取流失效，账号本身未必整体风控）
                // switchMode: "auth"   = 标记该账号风控/失效后切换
                CookieAccount? next = null;
                if (switchMode == "stream")
                {
                    next = _state.Accounts.FirstOrDefault(a => a.Uid != uid && IsAvailable(a, now));
                }
                else
                {
                    next = SelectNextLocked(uid, now);
                }
                if (next != null)
                {
                    oldUid = uid;
                    oldName = acc.Uname;
                    newUid = next.Uid;
                    newName = next.Uname;
                    _state.ActiveUid = next.Uid;
                    next.LastUsedAt = now;
                    newCookie = next.Cookie;
                    _lastSwitchUtc = DateTime.UtcNow;
                    _switchTargetUid = next.Uid;
                    switched = true;
                    ResetApiStatsLocked();
                    AddEventLocked("auto-switch", oldUid, newUid, $"当前账号不可用（{reason}），自动切换：{oldUid} → {newUid}");
                }
                else if (stateChanged)
                {
                    noAlternative = true;
                    ResetApiStatsLocked();
                    AddEventLocked("no-alternative", uid, null, $"当前账号不可用（{reason}），但没有其他可用账号");
                }
            }
            if (stateChanged || switched)
            {
                SaveLocked();
            }
        }

        if (switched)
        {
            Logger.Warning("Cookie 已自动切换：{OldUid}({OldName}) → {NewUid}({NewName})，原因：{Reason}", oldUid, oldName, newUid, newName, reason);
            ApplyCookieToConfig(newCookie ?? string.Empty);
            TriggerRefreshRooms("Cookie 被风控自动切换");
        }
        else if (noAlternative)
        {
            Logger.Warning("没有其他可用 Cookie 可供切换（原因：{Reason}），将继续使用当前账号并等待自动恢复检测", reason);
        }
    }

    private static CookieAccount? SelectNextLocked(long excludeUid, DateTime now)
    {
        if (_state == null || _state.Accounts.Count <= 1)
        {
            return null;
        }
        var list = _state.Accounts;
        int idx = list.FindIndex(a => a.Uid == excludeUid);
        for (int i = 1; i <= list.Count; i++)
        {
            var cand = list[(Math.Max(idx, 0) + i) % list.Count];
            if (cand.Uid == excludeUid)
            {
                continue;
            }
            if (IsAvailable(cand, now))
            {
                return cand;
            }
        }
        return null;
    }

    /// <summary>
    /// 由 Room 在弹幕服务器连续快速断开时调用。
    /// 先用当前账号调用一次用户信息接口确认是否真的失效/被风控，再决定是否切换，避免弹幕服务器故障导致误切。
    /// </summary>
    public static void ReportSuspectedDanmakuRisk(string reason)
    {
        try
        {
            long uid;
            string cookie;
            var nowUtc = DateTime.UtcNow;
            lock (Gate)
            {
                if (_state == null || _state.ActiveUid <= 0)
                {
                    return;
                }
                if (nowUtc - _lastSwitchUtc < SwitchGracePeriod)
                {
                    // 刚刚切换过，这多半是旧 Cookie 建立的连接断开，忽略
                    return;
                }
                if (nowUtc - _lastDanmakuCheckUtc < DanmakuCheckThrottle)
                {
                    return;
                }
                var acc = _state.Accounts.FirstOrDefault(a => a.Uid == _state.ActiveUid);
                if (acc == null)
                {
                    return;
                }
                uid = acc.Uid;
                cookie = acc.Cookie;
                _lastDanmakuCheckUtc = nowUtc;
                _pendingDanmakuUid = uid;
                _pendingDanmakuStartUtc = nowUtc;
            }
            Logger.Information("弹幕服务器连续快速断开（{Reason}），正在校验当前 Cookie UID {Uid}…", reason, uid);
            Task.Run(async () =>
            {
                CookieCheckResult check;
                try
                {
                    check = await CheckCookieAsync(cookie).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    check = new CookieCheckResult { Ok = false, Message = ex.Message };
                }
                lock (Gate)
                {
                    if (_pendingDanmakuUid == uid)
                    {
                        _pendingDanmakuUid = 0;
                    }
                }
                if (check.Ok)
                {
                    Logger.Information("弹幕服务器连续快速断开，但当前 Cookie（UID {Uid} {Uname}）校验正常，可能是弹幕服务器或网络波动，暂不切换", uid, check.Uname);
                    return;
                }
                if (check.Code == -101)
                {
                    ReportFailure(uid, invalid: true, "弹幕服务器连续快速断开且 Cookie 校验返回 -101（已失效）", fromApi: false);
                }
                else if (check.Code == -352)
                {
                    ReportFailure(uid, invalid: false, "弹幕服务器连续快速断开且 Cookie 校验返回 -352（被风控）", fromApi: false);
                }
                else
                {
                    Logger.Warning("弹幕服务器连续快速断开，但 Cookie 校验请求异常（{Message}），可能是网络问题，暂不切换", check.Message);
                }
            });
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "ReportSuspectedDanmakuRisk 出错");
        }
    }

    /// <summary>
    /// 用当前/备用账号的 Cookie 调一次 getDanmuInfo（WBI 签名）做探活：
    /// 这是判断“该账号能否连弹幕服务器”最直接的接口。返回 Ok 表示探活通过；
    /// Code=-352 表示被风控/人机校验；其余码（-101 等）或网络异常按失败处理。
    /// </summary>
    private static async Task<CookieCheckResult> CheckAccountRiskAsync(string cookie)
    {
        if (string.IsNullOrWhiteSpace(cookie))
        {
            return new CookieCheckResult { Ok = false, Message = "Cookie 为空" };
        }
        try
        {
            string img = "7cd084941338484aae1ad9425b84077c";
            string sub = "4932caff0ff746eab6f01bf08b70ac45";
            try
            {
                using var navReq = new HttpRequestMessage(HttpMethod.Get, "https://api.bilibili.com/x/web-interface/nav");
                navReq.Headers.TryAddWithoutValidation("Cookie", cookie);
                using var navResp = await Http.SendAsync(navReq).ConfigureAwait(false);
                var navText = await navResp.Content.ReadAsStringAsync().ConfigureAwait(false);
                using var navDoc = JsonDocument.Parse(navText);
                if (navDoc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
                    && data.TryGetProperty("wbi_img", out var wbiImg) && wbiImg.ValueKind == JsonValueKind.Object)
                {
                    var iu = wbiImg.TryGetProperty("img_url", out var iuEl) ? iuEl.GetString() ?? string.Empty : string.Empty;
                    var su = wbiImg.TryGetProperty("sub_url", out var suEl) ? suEl.GetString() ?? string.Empty : string.Empty;
                    var iKey = ExtractWbiKey(iu);
                    var sKey = ExtractWbiKey(su);
                    if (!string.IsNullOrEmpty(iKey) && !string.IsNullOrEmpty(sKey))
                    {
                        img = iKey;
                        sub = sKey;
                    }
                }
            }
            catch
            {
                // nav 失败时用兜底 key 继续尝试
            }

            var query = WbiSign(new Dictionary<string, string>
            {
                ["id"] = "1",
                ["type"] = "0",
                ["web_location"] = "444.8",
            }, img, sub);
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.live.bilibili.com/xlive/web-room/v1/index/getDanmuInfo?" + query);
            req.Headers.TryAddWithoutValidation("Cookie", cookie);
            using var resp = await Http.SendAsync(req).ConfigureAwait(false);
            var text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return new CookieCheckResult { Ok = false, Message = $"HTTP {(int)resp.StatusCode}" };
            }
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            int code = root.TryGetProperty("code", out var codeEl) && codeEl.ValueKind == JsonValueKind.Number ? codeEl.GetInt32() : -999;
            string uname = string.Empty;
            try
            {
                using var uReq = new HttpRequestMessage(HttpMethod.Get, "https://api.bilibili.com/x/web-interface/nav");
                uReq.Headers.TryAddWithoutValidation("Cookie", cookie);
                using var uResp = await Http.SendAsync(uReq).ConfigureAwait(false);
                var uText = await uResp.Content.ReadAsStringAsync().ConfigureAwait(false);
                using var uDoc = JsonDocument.Parse(uText);
                if (uDoc.RootElement.TryGetProperty("data", out var uData) && uData.ValueKind == JsonValueKind.Object
                    && uData.TryGetProperty("uname", out var unEl) && unEl.ValueKind == JsonValueKind.String)
                {
                    uname = unEl.GetString() ?? string.Empty;
                }
            }
            catch
            {
            }
            string apiMsg = root.TryGetProperty("message", out var msgEl) && msgEl.ValueKind == JsonValueKind.String ? msgEl.GetString() ?? string.Empty : string.Empty;
            bool voucher = root.TryGetProperty("data", out var dataEl) && dataEl.ValueKind == JsonValueKind.Object
                && dataEl.TryGetProperty("v_voucher", out var vEl) && vEl.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(vEl.GetString());
            if (code == 0)
            {
                return new CookieCheckResult { Ok = true, Code = 0, Uname = uname, Message = string.IsNullOrEmpty(uname) ? "弹幕鉴权通过" : "弹幕鉴权通过" };
            }
            string friendly = code switch
            {
                -352 when voucher => "弹幕鉴权返回 -352 且带 Gaia 人机校验（该账号需在浏览器完成验证）",
                -352 => "弹幕鉴权返回 -352（风控）",
                -101 => "账号未登录或 Cookie 已失效 (-101)",
                _ => $"弹幕鉴权返回 {code} {apiMsg}".Trim(),
            };
            int kind = code == -352 ? 1 : (code == -101 ? 2 : 3);
            return new CookieCheckResult { Ok = false, Code = code, RawCode = code, Kind = kind, Uname = uname, Message = friendly };
        }
        catch (Exception ex)
        {
            return new CookieCheckResult { Ok = false, Message = "探活请求出错：" + ex.Message };
        }
    }

    private static string? _fallbackToken;
    private static DateTime _fallbackExpireUtc = DateTime.MinValue;
    private static string _fallbackHostsJson = "[]";
    private static readonly object FallbackLock = new object();

    /// <summary>
    /// 由 PolicyWrappedApiClient.GetDanmakuServerAsync 在主接口（getDanmuInfo）抛异常后调用：
    /// 用当前 Cookie 走老接口 getConf 拿 token + 弹幕服务器列表（不需要 WBI、几乎不会 -352），
    /// 返回 JSON 字符串 "{\"code\":0,\"message\":\"\",\"data\":{\"token\":\"...\",\"host_list\":[...]}}"，
    /// 失败返回 null（让原异常继续抛出）。结果缓存 25 分钟，避免每房间重复请求。
    /// </summary>
    public static string? GetDanmuInfoFallbackAsync(int roomid, object? ex)
    {
        try
        {
            // 每次现取 token（token 有效期较短，且 getConf 单次请求成本低、风控口径宽）
            string cookie;
            lock (Gate)
            {
                cookie = UseCookieForBatch
                    ? (_state?.Accounts.FirstOrDefault(a => a.Uid == _state.ActiveUid)?.Cookie ?? string.Empty)
                    : string.Empty;
            }
            // 优先走缓存式的 getConf；超时 5 秒
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var host = _config?.LiveApiHost;
            if (string.IsNullOrWhiteSpace(host))
            {
                host = "https://api.live.bilibili.com";
            }
            using var req = new HttpRequestMessage(HttpMethod.Get, host.TrimEnd('/') + $"/room/v1/Danmu/getConf?room_id={roomid}&platform=web&player=web");
            if (!string.IsNullOrEmpty(cookie))
            {
                req.Headers.TryAddWithoutValidation("Cookie", cookie);
            }
            using var resp = Http.SendAsync(req, cts.Token).GetAwaiter().GetResult();
            var text = resp.Content.ReadAsStringAsync(cts.Token).GetAwaiter().GetResult();
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            int code = root.TryGetProperty("code", out var codeEl) && codeEl.ValueKind == JsonValueKind.Number ? codeEl.GetInt32() : -999;
            if (code != 0)
            {
                return null;
            }
            if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            {
                return null;
            }
            string token = data.TryGetProperty("token", out var tEl) && tEl.ValueKind == JsonValueKind.String ? tEl.GetString() ?? string.Empty : string.Empty;
            if (string.IsNullOrEmpty(token))
            {
                return null;
            }
            List<object> hosts = new();
            if (data.TryGetProperty("host_list", out var hl) && hl.ValueKind == JsonValueKind.Array)
            {
                foreach (var h in hl.EnumerateArray())
                {
                    hosts.Add(ReadHostItem(h));
                }
            }
            if (hosts.Count == 0 && data.TryGetProperty("host_server_list", out var hsl) && hsl.ValueKind == JsonValueKind.Array)
            {
                foreach (var h in hsl.EnumerateArray())
                {
                    hosts.Add(ReadHostItem(h));
                }
            }
            if (hosts.Count == 0)
            {
                hosts.Add(ReadHostItem(JsonDocument.Parse("{\"host\":\"broadcastlv.chat.bilibili.com\",\"port\":2243,\"wss_port\":443,\"ws_port\":2244}").RootElement));
            }
            string hostsJson = JsonSerializer.Serialize(hosts);
            lock (FallbackLock)
            {
                _fallbackToken = token;
                _fallbackHostsJson = hostsJson;
                _fallbackExpireUtc = DateTime.UtcNow.AddMinutes(25);
            }
            return BuildFallbackJson(token, hostsJson);
        }
        catch (Exception ex2)
        {
            Logger.Debug(ex2, "getDanmuInfo 失败后走 getConf 兜底也失败了");
            return null;
        }
    }

    private static Dictionary<string, object> ReadHostItem(JsonElement h)
    {
        string host = h.TryGetProperty("host", out var hostEl) && hostEl.ValueKind == JsonValueKind.String ? hostEl.GetString() ?? string.Empty : string.Empty;
        int wss = h.TryGetProperty("wss_port", out var wssEl) && wssEl.ValueKind == JsonValueKind.Number ? wssEl.GetInt32() : 443;
        int ws = h.TryGetProperty("ws_port", out var wsEl) && wsEl.ValueKind == JsonValueKind.Number ? wsEl.GetInt32() : 2244;
        int port = h.TryGetProperty("port", out var pEl) && pEl.ValueKind == JsonValueKind.Number ? pEl.GetInt32() : 2243;
        return new Dictionary<string, object> { ["host"] = host, ["port"] = port, ["wss_port"] = wss, ["ws_port"] = ws };
    }

    private static string BuildFallbackJson(string token, string hostsJson)
    {
        return "{\"code\":0,\"message\":\"\",\"ttl\":1,\"data\":{\"token\":\"" + token.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\",\"host_list\":" + hostsJson + "}}";
    }

    /// <summary>
    /// 供弹幕连接调度器调用：getDanmuInfo(WBI) 刚被 -352 拦截后，短时间（5 分钟）内返回 true，
    /// 让弹幕客户端直接走 getConf 兜底，避免上百个房间同时撞 getDanmuInfo 触发更长时间限流。
    /// </summary>
    public static bool IsDanmuInfoDown()
    {
        if (!_danmuInfoDown)
        {
            return false;
        }
        if (DateTime.UtcNow >= _danmuInfoDownUntil)
        {
            _danmuInfoDown = false;
            _danmuInfoDownUntil = DateTime.MinValue;
            return false;
        }
        return true;
    }

    /// <summary>
    /// 由 HttpApiClient.FetchAsTextAsync 调用：当主接口 getDanmuInfo 返回 -352（风控限流）时，
    /// 改用 getConf 拿 token+hosts 并返回等价的 JSON 文本，让上层当作鉴权成功继续连弹幕服务器。
    /// 其他情况原样返回 text。
    /// </summary>
    public static string RewriteDanmakuInfoResponse(long uid, string text, string? url)
    {
        try
        {
            if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(url) || url.IndexOf("getDanmuInfo", StringComparison.OrdinalIgnoreCase) < 0)
            {
                return text;
            }
            bool wantFallback = ConsumeDanmuFallbackNext();
            if (wantFallback)
            {
                int rid0 = ExtractIdFromUrl(url);
                if (rid0 > 0)
                {
                    _danmuInfoDown = true;
                    _danmuInfoDownUntil = DateTime.UtcNow.AddMinutes(5);
                    var fb0 = GetDanmuInfoFallbackAsync(rid0, null);
                    if (!string.IsNullOrEmpty(fb0))
                    {
                        return fb0;
                    }
                }
                return text;
            }
            bool failed = text.Contains("\"code\":-352", StringComparison.Ordinal) || text.Contains("\"code\": -352", StringComparison.Ordinal);
            if (!failed)
            {
                // getDanmuInfo 正常返回：解除降级标记
                _danmuInfoDown = false;
                _danmuInfoDownUntil = DateTime.MinValue;
                return text;
            }
            // getDanmuInfo 被 -352：进入 5 分钟冷却，后续房间直接走 getConf 兜底。
            // 注意：-352 时携带的 token 无效，必须改用 getConf 重新取，不能把 -352 文本交给上层。
            _danmuInfoDown = true;
            _danmuInfoDownUntil = DateTime.UtcNow.AddMinutes(5);
            int rid0b = ExtractIdFromUrl(url);
            if (rid0b > 0)
            {
                var fb0b = GetDanmuInfoFallbackAsync(rid0b, null);
                if (!string.IsNullOrEmpty(fb0b))
                {
                    Logger.Information("getDanmuInfo 返回 -352（风控限流），房间 {RoomId} 改用 getConf 兜底获取弹幕 token/服务器", rid0b);
                    return fb0b;
                }
            }
            return text;
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "RewriteDanmakuInfoResponse 出错");
            return text;
        }
    }

    // 弹幕连接调度：对齐 danmakus 的“串行排队”思路，防止上百个房间同时 getDanmuInfo/建 WS 触发 -352。
    private static readonly SemaphoreSlim DanmakuGate = new SemaphoreSlim(1, 1);
    private static DateTime _lastDanmakuConnectUtc = DateTime.MinValue;
    private static int _danmakuQueueCount;

    /// <summary>
    /// 由 DanmakuClient.ConnectAsync 调用：在调用 GetDanmakuServerAsync 前决定是否走 getConf 兜底。
    ///  · 若 getDanmuInfo 刚被 -352 且仍在冷却期（默认 5 分钟），则标记下次调用直接走 getConf，避免继续撞 -352；
    ///  · 若大量房间排队（首次启动 > 30 个）也主动走 getConf（getConf 不依赖 WBI，风控口径不同，实测可用）。
    /// </summary>
    public static void BeforeGetDanmakuServer()
    {
        try
        {
            bool useFallback = false;
            lock (Gate)
            {
                if (_danmuInfoDown && DateTime.UtcNow < _danmuInfoDownUntil)
                {
                    useFallback = true;
                }
                else if (Volatile.Read(ref _danmakuQueueCount) > 30)
                {
                    useFallback = true;
                }
            }
            Interlocked.Exchange(ref _danmuFallbackNext, useFallback ? 1 : 0);
        }
        catch
        {
        }
    }

    private static bool ConsumeDanmuFallbackNext()
    {
        return Interlocked.Exchange(ref _danmuFallbackNext, 0) != 0;
    }

    /// <summary>
    /// 由 DanmakuClient.ConnectAsync 在调用 getDanmuInfo 前调用：全局串行排队，
    /// 每个房间之间间隔约 1.5 秒（排队数多时 2.5 秒），避免大量房间同时鉴权/建连触发 -352。
    /// </summary>
    public static void AcquireDanmakuSlot()
    {
        try
        {
            Interlocked.Increment(ref _danmakuQueueCount);
            DanmakuGate.Wait();
            try
            {
                var now = DateTime.UtcNow;
                var gap = Volatile.Read(ref _danmakuQueueCount) > 30 ? TimeSpan.FromSeconds(2.5) : TimeSpan.FromSeconds(1.5);
                var wait = _lastDanmakuConnectUtc + gap - now;
                if (wait > TimeSpan.Zero)
                {
                    Thread.Sleep(wait);
                }
                _lastDanmakuConnectUtc = DateTime.UtcNow;
            }
            finally
            {
                Interlocked.Decrement(ref _danmakuQueueCount);
                DanmakuGate.Release();
            }
        }
        catch
        {
        }
    }

    private static int ExtractIdFromUrl(string url)
    {
        int q = url.IndexOf("id=", StringComparison.Ordinal);
        if (q < 0)
        {
            return 0;
        }
        int start = q + 3;
        int end = start;
        while (end < url.Length && char.IsDigit(url[end])) end++;
        return int.TryParse(url.Substring(start, end - start), out var rid) ? rid : 0;
    }

    private static string ExtractWbiKey(string url)
    {
        if (string.IsNullOrEmpty(url))
        {
            return string.Empty;
        }
        int slash = url.LastIndexOf('/');
        int dot = url.LastIndexOf('.');
        if (slash < 0 || dot <= slash + 1)
        {
            return string.Empty;
        }
        return url.Substring(slash + 1, dot - slash - 1);
    }

    private static readonly int[] WbiMixOrder = { 46, 47, 18, 2, 53, 8, 23, 32, 15, 50, 10, 31, 58, 3, 45, 35, 27, 43, 5, 49, 33, 9, 42, 19, 29, 28, 14, 39, 12, 38, 41, 13, 37, 48, 7, 16, 24, 55, 40, 61, 26, 17, 0, 1, 60, 51, 30, 4, 22, 25, 54, 21, 56, 59, 6, 63, 57, 62, 11, 36, 20, 34, 44, 52 };

    /// <summary>WBI 签名（与 bilibili-API-collect 的 getMixinKey + 参数排序 + md5 一致）。</summary>
    private static string WbiSign(Dictionary<string, string> parameters, string imgKey, string subKey)
    {
        var raw = imgKey + subKey;
        var sb = new System.Text.StringBuilder(32);
        foreach (var idx in WbiMixOrder)
        {
            if (idx < raw.Length)
            {
                sb.Append(raw[idx]);
            }
            if (sb.Length == 32)
            {
                break;
            }
        }
        var mixinKey = sb.ToString();
        var filtered = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var kv in parameters)
        {
            var v = (kv.Value ?? string.Empty).Replace("!", "").Replace("'", "").Replace("(", "").Replace(")", "").Replace("*", "");
            filtered[kv.Key] = v;
        }
        filtered["wts"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        var query = string.Join("&", filtered.Select(kv => Uri.EscapeDataString(kv.Key) + "=" + Uri.EscapeDataString(kv.Value)));
        var md5 = System.Security.Cryptography.MD5.HashData(Encoding.UTF8.GetBytes(query + mixinKey));
        var wRid = Convert.ToHexString(md5).ToLowerInvariant();
        return query + "&w_rid=" + wRid;
    }

    private static async Task<CookieCheckResult> CheckCookieAsync(string cookie)
    {
        if (string.IsNullOrWhiteSpace(cookie))
        {
            return new CookieCheckResult { Ok = false, Message = "Cookie 为空" };
        }
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.live.bilibili.com/xlive/web-ucenter/user/get_user_info");
            req.Headers.TryAddWithoutValidation("Cookie", cookie);
            using var resp = await Http.SendAsync(req).ConfigureAwait(false);
            var text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return new CookieCheckResult { Ok = false, Message = $"HTTP {(int)resp.StatusCode}" };
            }
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            int code = root.TryGetProperty("code", out var codeEl) && codeEl.ValueKind == JsonValueKind.Number ? codeEl.GetInt32() : -999;
            string apiMsg = root.TryGetProperty("message", out var msgEl) && msgEl.ValueKind == JsonValueKind.String ? msgEl.GetString() ?? string.Empty : string.Empty;
            if (code != 0)
            {
                string friendly = code switch
                {
                    -101 => "账号未登录或 Cookie 已失效 (-101)",
                    -352 => "触发风控校验 (-352)",
                    -403 => "访问权限不足 (-403)",
                    _ => $"接口返回 {code} {apiMsg}".Trim(),
                };
                return new CookieCheckResult { Ok = false, Code = code, Message = friendly };
            }
            long uid = 0;
            string uname = string.Empty;
            if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
            {
                if (data.TryGetProperty("uid", out var uidEl))
                {
                    if (uidEl.ValueKind == JsonValueKind.Number && uidEl.TryGetInt64(out var u))
                    {
                        uid = u;
                    }
                    else if (uidEl.ValueKind == JsonValueKind.String && long.TryParse(uidEl.GetString(), out var u2))
                    {
                        uid = u2;
                    }
                }
                if (data.TryGetProperty("uname", out var unameEl) && unameEl.ValueKind == JsonValueKind.String)
                {
                    uname = unameEl.GetString() ?? string.Empty;
                }
            }
            return new CookieCheckResult
            {
                Ok = true,
                Code = 0,
                Uid = uid,
                Uname = uname,
                Message = string.IsNullOrEmpty(uname) ? "校验通过" : $"校验通过：{uname}",
            };
        }
        catch (Exception ex)
        {
            return new CookieCheckResult { Ok = false, Message = "校验请求出错：" + ex.Message };
        }
    }

    // ---------------------------------------------------------------------
    // 定时恢复探测
    // ---------------------------------------------------------------------

    private static void StartProbeTimerLocked()
    {
        if (_probeTimer != null)
        {
            return;
        }
        _probeTimer = new Timer(_ => { _ = Task.Run(ProbeTickAsync); }, null, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(60));
    }

    private static async Task ProbeTickAsync()
    {
        if (Interlocked.CompareExchange(ref _probeRunning, 1, 0) != 0)
        {
            return;
        }
        try
        {
            // 每分钟顺带刷新一次批量开播状态缓存（get_status_info_by_uids）
            try { await EnsureStatusCacheAsync(force: false).ConfigureAwait(false); } catch { }
            var now = DateTime.Now;
            var nowUtc = DateTime.UtcNow;
            long activeUid = 0;
            string activeCookie = string.Empty;
            bool activeHasRisk = false;
            bool activeIsInvalid = false;
            DateTime activeCooldown = DateTime.MinValue;
            List<(long Uid, string Cookie, string Uname, bool Cooling)>? standby = null;

            lock (Gate)
            {
                if (_state == null || _config == null)
                {
                    return;
                }
                var active = _state.Accounts.FirstOrDefault(a => a.Uid == _state.ActiveUid);
                if (active == null)
                {
                    return;
                }
                activeUid = active.Uid;
                activeCookie = active.Cookie;
                activeHasRisk = active.RiskAt.HasValue;
                activeIsInvalid = active.Invalid;
                activeCooldown = active.CooldownUntil ?? DateTime.MinValue;
                if (_state.Accounts.Count > 1 && nowUtc - _lastStandbyVerifyUtc >= TimeSpan.FromMinutes(10))
                {
                    _lastStandbyVerifyUtc = nowUtc;
                    standby = new List<(long, string, string, bool)>();
                    foreach (var a in _state.Accounts)
                    {
                        if (a.Uid == activeUid || a.Enabled == false || a.Invalid)
                        {
                            continue;
                        }
                        standby.Add((a.Uid, a.Cookie, a.Uname, IsCoolingDown(a, now)));
                    }
                }
            }

            // 1) 当前账号处于风控/失效状态：冷却结束或超过 90 秒就重新探测，确认是否能自动恢复
            bool needActiveProbe = activeIsInvalid
                || (activeHasRisk && (activeCooldown <= now || nowUtc - _lastRecoveryProbeUtc >= TimeSpan.FromSeconds(60)));
            if (needActiveProbe && nowUtc - _lastRecoveryProbeUtc >= TimeSpan.FromSeconds(15))
            {
                _lastRecoveryProbeUtc = nowUtc;
                var check = await CheckAccountRiskAsync(activeCookie).ConfigureAwait(false);
                bool recovered = false;
                bool switched = false;
                bool activeStillBad = false;
                long oldUid = 0, newUid = 0;
                string oldName = string.Empty, newName = string.Empty;
                string newCookie = string.Empty;

                lock (Gate)
                {
                    if (_state == null || _state.ActiveUid != activeUid)
                    {
                        return;
                    }
                    var acc = _state.Accounts.FirstOrDefault(a => a.Uid == activeUid);
                    if (acc == null || acc.Cookie != activeCookie)
                    {
                        return;
                    }
                    acc.LastCheckAt = DateTime.Now;
                    acc.LastCheckMessage = check.Message;
                    if (check.Ok)
                    {
                        acc.Uname = string.IsNullOrEmpty(check.Uname) ? acc.Uname : check.Uname;
                        acc.Invalid = false;
                        acc.RiskAt = null;
                        acc.CooldownUntil = null;
                        acc.RiskCount = 0;
                        acc.LastError = null;
                        recovered = true;
                        AddEventLocked("recovered", acc.Uid, null, $"当前账号 {acc.Uid}（{acc.Uname}）探活通过，已恢复可用");
                        Logger.Information("Cookie UID {Uid}（{Uname}）探活通过，已恢复正常", acc.Uid, acc.Uname);
                        SaveLocked();
                    }
                    else if (check.Code == -101)
                    {
                        acc.Invalid = true;
                        acc.LastError = check.Message;
                        activeStillBad = true;
                        // 当前账号确认失效：尝试切到备用账号
                        var next = SelectNextLocked(acc.Uid, DateTime.Now);
                        if (next != null)
                        {
                            oldUid = acc.Uid;
                            oldName = acc.Uname;
                            newUid = next.Uid;
                            newName = next.Uname;
                            newCookie = next.Cookie;
                            _state.ActiveUid = next.Uid;
                            next.LastUsedAt = DateTime.Now;
                            _lastSwitchUtc = DateTime.UtcNow;
                            ResetApiStatsLocked();
                            switched = true;
                            AddEventLocked("auto-switch", oldUid, newUid, $"当前账号已失效（{check.Message}），自动切换：{oldUid} → {newUid}");
                        }
                        SaveLocked();
                    }
                    else
                    {
                        // 仍然异常（-352 或网络错误之类的）：保持冷却，稍后再探测
                        acc.RiskAt = DateTime.Now;
                        acc.CooldownUntil = DateTime.Now.AddMinutes(1);
                        acc.LastError = check.Message;
                        SaveLocked();
                    }
                }

                if (switched)
                {
                    Logger.Warning("Cookie 已自动切换：{OldUid}({OldName}) → {NewUid}({NewName})，原因：{Reason}", oldUid, oldName, newUid, newName, "当前账号失效");
                    ApplyCookieToConfig(newCookie);
                    TriggerRefreshRooms("Cookie 失效自动切换");
                }
                else if (recovered)
                {
                    TriggerRefreshRooms("当前 Cookie 自动恢复");
                }
                else if (activeStillBad)
                {
                    Logger.Warning("当前账号仍不可用（{Reason}），且没有其他可用 Cookie", check.Message);
                }
            }

            // 2) 备用账号的冷却到期 / 定时验证：确认是否仍可用
            if (standby != null)
            {
                foreach (var item in standby)
                {
                    if (!item.Cooling && nowUtc - _lastRecoveryProbeUtc < TimeSpan.FromSeconds(5))
                    {
                        // 本轮刚探测过当前账号，备用账号的探测也放到下一个 tick，避免一下子发太多请求
                    }
                    if (item.Cooling && nowUtc - _lastRecoveryProbeUtc < TimeSpan.FromSeconds(10))
                    {
                        continue;
                    }
                    var check = await CheckAccountRiskAsync(item.Cookie).ConfigureAwait(false);
                    bool recovered = false;
                    bool invalid = false;
                    lock (Gate)
                    {
                        var acc = _state?.Accounts.FirstOrDefault(a => a.Uid == item.Uid);
                        if (acc == null || acc.Cookie != item.Cookie)
                        {
                            continue;
                        }
                        acc.LastCheckAt = DateTime.Now;
                        acc.LastCheckMessage = check.Message;
                        if (check.Ok)
                        {
                            acc.Uname = string.IsNullOrEmpty(check.Uname) ? acc.Uname : check.Uname;
                            acc.Invalid = false;
                            acc.RiskAt = null;
                            acc.CooldownUntil = null;
                            acc.RiskCount = 0;
                            acc.LastError = null;
                            recovered = true;
                            AddEventLocked("recovered", acc.Uid, null, $"账号 {acc.Uid}（{acc.Uname}）定时探活正常，已恢复为可用");
                        }
                        else if (check.Code == -101)
                        {
                            invalid = true;
                            acc.Invalid = true;
                            acc.LastError = check.Message;
                        }
                        else
                        {
                            acc.LastError = check.Message;
                            // 冷却中的账号保持冷却，不要一次探测失败就再次加重惩罚
                        }
                        SaveLocked();
                    }
                    if (recovered)
                    {
                        Logger.Information("备用 Cookie UID {Uid}（{Uname}）定时探活通过，已恢复为可用", item.Uid, item.Uname);
                    }
                    else if (invalid)
                    {
                        Logger.Warning("备用 Cookie UID {Uid} 已失效：{Reason}", item.Uid, check.Message);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "Cookie 自动恢复探测出错");
        }
        finally
        {
            Volatile.Write(ref _probeRunning, 0);
        }
    }

    // ---------------------------------------------------------------------
    // 批量房间信息/开播状态（对齐 danmakus：get_status_info_by_uids 批量 + room_init 兜底）
    // ---------------------------------------------------------------------

    public sealed class StatusEntry
    {
        public int RoomId { get; set; }
        public long Uid { get; set; }
        public int LiveStatus { get; set; }
        public string Title { get; set; } = string.Empty;
        public string Uname { get; set; } = string.Empty;
        public string AreaName { get; set; } = string.Empty;
        public string ParentAreaName { get; set; } = string.Empty;
        public long LiveTime { get; set; }
        public DateTime FetchedAtUtc { get; set; }
    }

    public sealed class RoomStatusSnapshot
    {
        public int RoomId { get; set; }
        public long Uid { get; set; }
        public int LiveStatus { get; set; }
        public string Title { get; set; } = string.Empty;
        public string Uname { get; set; } = string.Empty;
        public string AreaName { get; set; } = string.Empty;
        public string ParentAreaName { get; set; } = string.Empty;
        public long LiveTime { get; set; }
        public DateTime FetchedAtUtc { get; set; }
    }

    private static readonly Regex UidFromUrl = new(@"[?&]uids(?:\[\])?=(\d+)", RegexOptions.Compiled);

    /// <summary>
    /// 供 HttpApiClient.FetchAsTextAsync 调用：拦截 getInfoByRoom 的响应文本，
    /// 用批量缓存/批量接口（get_status_info_by_uids / room_init / get_info）重写为完整房间信息 JSON。
    /// 这样上百个房间的房间信息拉取被收敛为极少量请求，避免逐个 getInfoByRoom 被 -352 风控。
    /// 非 getInfoByRoom / 解析失败时原样返回 text。
    /// </summary>
    public static string RewriteRoomInfoResponse(string text, string? url)
    {
        try
        {
            if (string.IsNullOrEmpty(url) || url.IndexOf("getInfoByRoom", StringComparison.OrdinalIgnoreCase) < 0)
            {
                return text;
            }
            int roomId = 0;
            int q = url.IndexOf("room_id=", StringComparison.Ordinal);
            if (q >= 0)
            {
                int start = q + "room_id=".Length;
                int end = start;
                while (end < url.Length && char.IsDigit(url[end])) end++;
                int.TryParse(url.Substring(start, end - start), out roomId);
            }
            if (roomId <= 0)
            {
                return text;
            }
            // 统一走批量缓存（get_status_info_by_uids / room_init / get_info），不再逐个请求 getInfoByRoom，
            // 避免上百个房间同时 getInfoByRoom 触发 -352。
            var entry = GetRoomInfoEntry(roomId, forceRefresh: false, timeoutSeconds: 12);
            if (entry == null)
            {
                return text;
            }
            return BuildRoomInfoJson(entry);
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "RewriteRoomInfoResponse 出错");
            return text;
        }
    }

    /// <summary>供 Room.FetchRoomInfoAsync 补丁调用：直接拿房间信息条目（不走 getInfoByRoom），失败返回 null。</summary>
    public static StatusEntry? GetRoomInfoEntry(int roomId, bool forceRefresh = false, int timeoutSeconds = 15)
    {
        try
        {
            InitBatchState();
            lock (_statusCache)
            {
                if (!forceRefresh && _statusCache.TryGetValue(roomId, out var hit) && (DateTime.UtcNow - hit.FetchedAtUtc).TotalSeconds < 60)
                {
                    return hit;
                }
            }
            // 等一轮批量预热（最多 ~8 秒），让大多数房间直接命中缓存。
            // 只有“还没有任何缓存”或“批量刷新正在进行”时才等，避免逐个房间重复阻塞。
            bool noCache;
            lock (_statusCache)
            {
                noCache = _statusCache.Count == 0;
            }
            if (noCache || Volatile.Read(ref _statusFetchRunning) != 0)
            {
                try
                {
                    var prewarm = EnsureStatusCacheAsync(force: false);
                    if (!prewarm.Wait(8000))
                    {
                        Logger.Debug("批量状态预热超时，房间 {RoomId} 走单房间兜底", roomId);
                    }
                }
                catch
                {
                }
                lock (_statusCache)
                {
                    if (_statusCache.TryGetValue(roomId, out var hit) && hit.Uid > 0)
                    {
                        return hit;
                    }
                }
            }
            return ResolveRoomInfoSingle(roomId, timeoutSeconds);
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "GetRoomInfoEntry({RoomId}) 出错", roomId);
            return null;
        }
    }

    private static void InitBatchState()
    {
        if (Interlocked.CompareExchange(ref _roomInfoResolved, 1, 0) == 0)
        {
            _roomInfoResolvedAtUtc = DateTime.UtcNow;
            // 后台预热：立即抓一遍批量状态 + uid 映射
            _ = Task.Run(() => EnsureStatusCacheAsync(force: true));
        }
    }

    private static string BuildRoomInfoJson(StatusEntry e)
    {
        var dom = new Dictionary<string, object?>
        {
            ["room_info"] = new Dictionary<string, object?>
            {
                ["uid"] = e.Uid,
                ["room_id"] = e.RoomId,
                ["short_id"] = 0,
                ["live_status"] = e.LiveStatus,
                ["title"] = e.Title ?? string.Empty,
                ["area_name"] = e.AreaName ?? string.Empty,
                ["parent_area_name"] = e.ParentAreaName ?? string.Empty,
                ["live_start_time"] = e.LiveTime,
            },
            ["anchor_info"] = new Dictionary<string, object?>
            {
                ["base_info"] = new Dictionary<string, object?>
                {
                    ["uname"] = e.Uname ?? string.Empty,
                },
            },
            ["live_status"] = e.LiveStatus,
        };
        var root = new Dictionary<string, object?>
        {
            ["code"] = 0,
            ["message"] = "ok",
            ["msg"] = "ok",
            ["ttl"] = 1,
            ["data"] = dom,
        };
        return JsonSerializer.Serialize(root, ApiJson);
    }

    private static StatusEntry? ResolveRoomInfoSingle(int roomId, int timeoutSeconds)
    {
        // 1) 已有缓存（最快路径；批量预热由 GetRoomInfoEntry / InitBatchState 负责，不在这里重复触发）
        lock (_statusCache)
        {
            if (_statusCache.TryGetValue(roomId, out var hit) && hit.Uid > 0)
            {
                return hit;
            }
        }
        // 2) room_init 拿 uid + live_status
        long uid = 0;
        int liveStatus = 0;
        try
        {
            using var doc = HttpGetJson($"https://api.live.bilibili.com/room/v1/Room/room_init?id={roomId}", null, timeoutSeconds);
            if (doc != null && doc.RootElement.TryGetProperty("code", out var codeEl) && codeEl.GetInt32() == 0
                && doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
            {
                uid = ReadLong(data, "uid");
                liveStatus = (int)ReadLong(data, "live_status");
            }
        }
        catch
        {
        }
        // 3) get_info 拿标题/分区（不需要 WBI）
        string title = string.Empty, area = string.Empty, parentArea = string.Empty, uname = string.Empty;
        long liveTime = 0;
        try
        {
            using var doc = HttpGetJson($"https://api.live.bilibili.com/room/v1/Room/get_info?room_id={roomId}", null, timeoutSeconds);
            if (doc != null && doc.RootElement.TryGetProperty("code", out var codeEl) && codeEl.GetInt32() == 0
                && doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
            {
                if (uid <= 0) uid = ReadLong(data, "uid");
                liveStatus = (int)ReadLong(data, "live_status");
                title = ReadString(data, "title");
                area = ReadString(data, "area_name");
                parentArea = ReadString(data, "parent_area_name");
                if (data.TryGetProperty("live_time", out var ltEl) && ltEl.ValueKind == JsonValueKind.Number) liveTime = ltEl.GetInt64();
            }
        }
        catch
        {
        }
        if (uid > 0)
        {
            lock (_statusCache) { _uidToRoom[uid] = roomId; }
            var st = FetchStatusByUids(new List<long> { uid });
            if (st.TryGetValue(uid, out var batch))
            {
                title = string.IsNullOrEmpty(batch.Title) ? title : batch.Title;
                area = string.IsNullOrEmpty(batch.AreaName) ? area : batch.AreaName;
                parentArea = string.IsNullOrEmpty(batch.ParentAreaName) ? parentArea : batch.ParentAreaName;
                uname = batch.Uname;
                if (batch.LiveStatus > 0) liveStatus = batch.LiveStatus;
                if (batch.LiveTime > 0) liveTime = batch.LiveTime;
            }
        }
        var entry = new StatusEntry
        {
            RoomId = roomId,
            Uid = uid,
            LiveStatus = liveStatus,
            Title = title,
            Uname = uname,
            AreaName = area,
            ParentAreaName = parentArea,
            LiveTime = liveTime,
            FetchedAtUtc = DateTime.UtcNow,
        };
        lock (_statusCache) { _statusCache[roomId] = entry; }
        return entry;
    }

    /// <summary>批量拉取所有「已配置房间」的开播状态，结果写进 _statusCache / _uidToRoom。</summary>
    private static async Task EnsureStatusCacheAsync(bool force)
    {
        if (!force && DateTime.UtcNow - _statusFetchUtc < TimeSpan.FromSeconds(40))
        {
            return;
        }
        if (DateTime.UtcNow < _statusBackoffUntilUtc)
        {
            return;
        }
        if (Interlocked.CompareExchange(ref _statusFetchRunning, 1, 0) != 0)
        {
            return;
        }
        try
        {
            var recorder = _recorder;
            var roomIds = new List<int>();
            try
            {
                if (recorder != null)
                {
                    roomIds = recorder.Rooms.Select(r => r.RoomConfig.RoomId).Where(id => id > 0).Distinct().ToList();
                }
            }
            catch
            {
            }
            if (roomIds.Count == 0)
            {
                return;
            }
            // 先确保每个 roomId 有 uid（走 room_init；如果某房间在 _statusCache 已有 uid 就直接用）
            var pairs = new List<(int RoomId, long Uid)>();
            lock (_statusCache)
            {
                foreach (var rid in roomIds)
                {
                    if (_statusCache.TryGetValue(rid, out var e) && e.Uid > 0 && e.LiveStatus >= 0 && (DateTime.UtcNow - e.FetchedAtUtc).TotalSeconds < 120)
                    {
                        pairs.Add((rid, e.Uid));
                    }
                }
            }
            var missing = roomIds.Where(rid => pairs.All(p => p.RoomId != rid)).ToList();
            if (missing.Count > 0)
            {
                // 使用有界并发调 room_init（免登录，不依赖 WBI），拿 uid + live_status
                var sem = new SemaphoreSlim(8, 8);
                var tasks = missing.Select(async rid =>
                {
                    await sem.WaitAsync().ConfigureAwait(false);
                    try
                    {
                        using var doc = await HttpGetJsonAsync($"https://api.live.bilibili.com/room/v1/Room/room_init?id={rid}", null, 6).ConfigureAwait(false);
                        if (doc != null && doc.RootElement.TryGetProperty("code", out var cEl) && cEl.GetInt32() == 0
                            && doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
                        {
                            long uid = ReadLong(data, "uid");
                            int live = (int)ReadLong(data, "live_status");
                            if (uid > 0)
                            {
                                var e = new StatusEntry { RoomId = rid, Uid = uid, LiveStatus = live, FetchedAtUtc = DateTime.UtcNow };
                                lock (_statusCache)
                                {
                                    if (_statusCache.TryGetValue(rid, out var old) && old.Uid == uid)
                                    {
                                        old.LiveStatus = live;
                                        old.FetchedAtUtc = DateTime.UtcNow;
                                    }
                                    else
                                    {
                                        _statusCache[rid] = e;
                                    }
                                    _uidToRoom[uid] = rid;
                                }
                                return (rid, uid);
                            }
                        }
                    }
                    catch
                    {
                    }
                    finally
                    {
                        sem.Release();
                    }
                    return (rid, 0L);
                }).ToArray();
                var results = await Task.WhenAll(tasks).ConfigureAwait(false);
                pairs.AddRange(results.Where(r => r.Item2 > 0));
            }
            // 批量查开播状态（uid 每批 50，数据源 get_status_info_by_uids，免登录）
            var uids = pairs.Select(p => p.Uid).Where(u => u > 0).Distinct().ToList();
            if (uids.Count > 0)
            {
                var status = await Task.Run(() => FetchStatusByUids(uids)).ConfigureAwait(false);
                lock (_statusCache)
                {
                    foreach (var p in pairs)
                    {
                        if (!status.TryGetValue(p.Uid, out var s))
                        {
                            continue;
                        }
                        if (_statusCache.TryGetValue(p.RoomId, out var e))
                        {
                            e.LiveStatus = s.LiveStatus;
                            if (!string.IsNullOrEmpty(s.Title)) e.Title = s.Title;
                            if (!string.IsNullOrEmpty(s.Uname)) e.Uname = s.Uname;
                            if (!string.IsNullOrEmpty(s.AreaName)) e.AreaName = s.AreaName;
                            if (!string.IsNullOrEmpty(s.ParentAreaName)) e.ParentAreaName = s.ParentAreaName;
                            if (s.LiveTime > 0) e.LiveTime = s.LiveTime;
                            e.FetchedAtUtc = DateTime.UtcNow;
                        }
                        else
                        {
                            s.RoomId = p.RoomId;
                            _statusCache[p.RoomId] = s;
                        }
                    }
                }
            }
            _statusFetchUtc = DateTime.UtcNow;
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "EnsureStatusCacheAsync 出错");
            _statusBackoffUntilUtc = DateTime.UtcNow.AddSeconds(30);
        }
        finally
        {
            Interlocked.Exchange(ref _statusFetchRunning, 0);
        }
    }

    /// <summary>get_status_info_by_uids：uid 每批 50，5 并发；失败返回空且 120 秒内不再重试（防 412 风控）。</summary>
    private static Dictionary<long, StatusEntry> FetchStatusByUids(List<long> uids)
    {
        var result = new Dictionary<long, StatusEntry>();
        const int batch = 50;
        const int workers = 5;
        var chunks = new List<List<long>>();
        for (int i = 0; i < uids.Count; i += batch)
        {
            chunks.Add(uids.GetRange(i, Math.Min(batch, uids.Count - i)));
        }
        var sem = new SemaphoreSlim(workers, workers);
        var tasks = chunks.Select(async chunk =>
        {
            await sem.WaitAsync().ConfigureAwait(false);
            try
            {
                var qs = string.Join("&", chunk.Select(u => "uids[]=" + u));
                using var doc = await HttpGetJsonAsync("https://api.live.bilibili.com/room/v1/Room/get_status_info_by_uids?" + qs, null, 8).ConfigureAwait(false);
                if (doc == null || !doc.RootElement.TryGetProperty("code", out var cEl) || cEl.GetInt32() != 0)
                {
                    if (doc != null && doc.RootElement.TryGetProperty("code", out var c2) && (c2.GetInt32() == 412 || c2.GetInt32() == -352))
                    {
                        _statusBackoffUntilUtc = DateTime.UtcNow.AddSeconds(120);
                    }
                    return;
                }
                if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
                {
                    return;
                }
                foreach (var prop in data.EnumerateObject())
                {
                    if (!long.TryParse(prop.Name, out var uid) || prop.Value.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }
                    var v = prop.Value;
                    var e = new StatusEntry
                    {
                        Uid = uid,
                        LiveStatus = (int)ReadLong(v, "live_status"),
                        Title = ReadString(v, "title"),
                        Uname = ReadString(v, "uname"),
                        AreaName = ReadString(v, "area_name"),
                        ParentAreaName = ReadString(v, "area_name_parent"),
                        LiveTime = ReadLong(v, "live_time"),
                        FetchedAtUtc = DateTime.UtcNow,
                    };
                    lock (result)
                    {
                        result[uid] = e;
                    }
                }
            }
            catch
            {
            }
            finally
            {
                sem.Release();
            }
        }).ToArray();
        Task.WaitAll(tasks, 15000);
        return result;
    }

    private static long ReadLong(JsonElement obj, string name)
    {
        if (obj.TryGetProperty(name, out var el))
        {
            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var v)) return v;
            if (el.ValueKind == JsonValueKind.String && long.TryParse(el.GetString(), out var v2)) return v2;
        }
        return 0;
    }

    private static string ReadString(JsonElement obj, string name)
    {
        if (obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String)
        {
            return el.GetString() ?? string.Empty;
        }
        return string.Empty;
    }

    private static async Task<JsonDocument?> HttpGetJsonAsync(string url, string? cookie, int timeoutSeconds)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(2, timeoutSeconds)));
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            if (!string.IsNullOrEmpty(cookie))
            {
                req.Headers.TryAddWithoutValidation("Cookie", cookie);
            }
            req.Headers.TryAddWithoutValidation("Referer", "https://live.bilibili.com/");
            using var resp = await Http.SendAsync(req, cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }
            var text = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            return JsonDocument.Parse(text);
        }
        catch
        {
            return null;
        }
    }

    private static JsonDocument? HttpGetJson(string url, string? cookie, int timeoutSeconds)
    {
        return HttpGetJsonAsync(url, cookie, timeoutSeconds).GetAwaiter().GetResult();
    }

    /// <summary>房间状态诊断接口用：返回当前缓存里的房间状态列表。</summary>
    public static object[] GetRoomStatusSnapshot()
    {
        lock (_statusCache)
        {
            return _statusCache.Values
                .OrderBy(e => e.RoomId)
                .Select(e => (object)new
                {
                    e.RoomId,
                    e.Uid,
                    e.LiveStatus,
                    e.Title,
                    e.Uname,
                    e.AreaName,
                    e.ParentAreaName,
                    e.LiveTime,
                    fetchedAgoSeconds = Math.Max(0, (int)(DateTime.UtcNow - e.FetchedAtUtc).TotalSeconds),
                })
                .ToArray();
        }
    }

    /// <summary>房间状态诊断接口用：返回批量刷新统计。</summary>
    public static object GetRoomStatusStats()
    {
        lock (_statusCache)
        {
            return new
            {
                cached = _statusCache.Count,
                statusFetchUtc = _statusFetchUtc == DateTime.MinValue ? (DateTime?)null : _statusFetchUtc,
                statusBackoffUntilUtc = _statusBackoffUntilUtc == DateTime.MinValue ? (DateTime?)null : _statusBackoffUntilUtc,
                danmuInfoDown = _danmuInfoDown,
            };
        }
    }

    /// <summary>供定时刷新/诊断接口使用：异步刷新一次批量状态缓存。</summary>
    public static Task RefreshRoomStatusesAsync()
    {
        InitBatchState();
        return EnsureStatusCacheAsync(force: true);
    }

    // ---------------------------------------------------------------------
    // 配置同步 / 房间刷新
    // ---------------------------------------------------------------------

    private static void ApplyCookieToConfig(string cookie)
    {
        var cfg = _config;
        if (cfg == null)
        {
            return;
        }
        try
        {
            if (!string.Equals(cfg.Cookie ?? string.Empty, cookie ?? string.Empty, StringComparison.Ordinal))
            {
                cfg.Cookie = cookie;
            }
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "同步当前 Cookie 到全局配置时出错");
        }
    }

    private static void TriggerRefreshRooms(string reason)
    {
        var recorder = _recorder;
        if (recorder == null)
        {
            return;
        }
        if (Interlocked.CompareExchange(ref _refreshRunning, 1, 0) != 0)
        {
            Interlocked.Exchange(ref _refreshRequested, 1);
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                do
                {
                    Interlocked.Exchange(ref _refreshRequested, 0);
                    try
                    {
                        var rooms = recorder.Rooms.ToArray();
                        Logger.Information("正在刷新 {Count} 个房间以应用 Cookie 变更（{Reason}）", rooms.Length, reason);
                        // 逐个节流刷新，避免短时间内大量请求触发 B 站接口限流/风控
                        foreach (var room in rooms)
                        {
                            try
                            {
                                await room.RefreshRoomInfoAsync().ConfigureAwait(false);
                            }
                            catch (Exception ex)
                            {
                                Logger.Debug(ex, "刷新房间 {RoomId} 失败", room.RoomConfig.RoomId);
                            }
                            await Task.Delay(300).ConfigureAwait(false);
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.Debug(ex, "刷新房间列表时出错");
                    }
                }
                while (Volatile.Read(ref _refreshRequested) != 0);
            }
            finally
            {
                Interlocked.Exchange(ref _refreshRunning, 0);
                if (Volatile.Read(ref _refreshRequested) != 0)
                {
                    TriggerRefreshRooms(reason);
                }
            }
        });
    }
}
