using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using BililiveRecorder.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace BililiveRecorder.CookiePool;

public static class CookiePoolWebBridge
{
    private static string? _script;

    private static string GetScript()
    {
        if (_script != null)
        {
            return _script;
        }
        var asm = typeof(CookiePoolWebBridge).Assembly;
        using var stream = asm.GetManifestResourceStream("BililiveRecorder.CookiePool.cookiepool.js");
        if (stream == null)
        {
            _script = "console.error('cookiepool.js resource missing');";
            return _script;
        }
        using var reader = new StreamReader(stream, Encoding.UTF8);
        _script = reader.ReadToEnd();
        return _script;
    }

    public static IApplicationBuilder UseCookiePool(this IApplicationBuilder app)
    {
        try
        {
            var recorder = app.ApplicationServices.GetService(typeof(IRecorder)) as IRecorder;
            if (recorder != null)
            {
                CookiePoolManager.Init(recorder.Config.Global, recorder);
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.ForContext("SourceContext", "BililiveRecorder.CookiePool").Warning(ex, "初始化 Cookie 池失败");
        }

        return app.Use(async (context, next) =>
        {
            var path = context.Request.Path.Value ?? string.Empty;
            if (path.Equals("/ui/cookiepool.js", StringComparison.OrdinalIgnoreCase)
                || path.Equals("/cookiepool.js", StringComparison.OrdinalIgnoreCase))
            {
                context.Response.StatusCode = 200;
                context.Response.ContentType = "text/javascript; charset=utf-8";
                context.Response.Headers["Cache-Control"] = "no-cache, no-store";
                await context.Response.WriteAsync(GetScript(), Encoding.UTF8).ConfigureAwait(false);
                return;
            }
            if (path.StartsWith("/api/cookiepool/", StringComparison.OrdinalIgnoreCase))
            {
                await HandleApiAsync(context, path.Substring("/api/cookiepool/".Length)).ConfigureAwait(false);
                return;
            }
            await next().ConfigureAwait(false);
        });
    }

    private static async Task HandleApiAsync(HttpContext context, string action)
    {
        try
        {
            action = action.Trim('/').ToLowerInvariant();
            string body = string.Empty;
            if (HttpMethods.IsPost(context.Request.Method))
            {
                using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
                body = await reader.ReadToEndAsync().ConfigureAwait(false);
            }

            ApiResult result;
            switch (action)
            {
                case "accounts":
                case "state":
                    result = CookiePoolManager.GetState();
                    break;
                case "import":
                {
                    string cookieText = body;
                    var trimmed = body.TrimStart();
                    if (trimmed.StartsWith("{", StringComparison.Ordinal))
                    {
                        try
                        {
                            using var doc = JsonDocument.Parse(body);
                            if (doc.RootElement.TryGetProperty("cookie", out var c) && c.ValueKind == JsonValueKind.String)
                            {
                                cookieText = c.GetString() ?? string.Empty;
                            }
                        }
                        catch
                        {
                            // 不是 JSON，按原始文本处理
                        }
                    }
                    result = await CookiePoolManager.ImportCookiesAsync(cookieText).ConfigureAwait(false);
                    break;
                }
                case "activate":
                {
                    long uid = ReadUid(body);
                    result = CookiePoolManager.Activate(uid);
                    break;
                }
                case "delete":
                {
                    long uid = ReadUid(body);
                    result = CookiePoolManager.Delete(uid);
                    break;
                }
                case "test":
                {
                    long uid = ReadUid(body);
                    result = await CookiePoolManager.TestAsync(uid).ConfigureAwait(false);
                    break;
                }
                case "roomstatus":
                {
                    if (HttpMethods.IsPost(context.Request.Method))
                    {
                        await CookiePoolManager.RefreshRoomStatusesAsync().ConfigureAwait(false);
                    }
                    var rooms = CookiePoolManager.GetRoomStatusSnapshot();
                    result = new ApiResult
                    {
                        Ok = true,
                        Rooms = rooms.ToList(),
                        Stats = CookiePoolManager.GetRoomStatusStats(),
                    };
                    break;
                }
                default:
                    result = new ApiResult { Ok = false, Message = "未知操作：" + action };
                    break;
            }

            context.Response.StatusCode = 200;
            context.Response.ContentType = "application/json; charset=utf-8";
            context.Response.Headers["Cache-Control"] = "no-cache, no-store";
            var json = JsonSerializer.Serialize(result, CookiePoolManager.ApiJson);
            await context.Response.WriteAsync(json, Encoding.UTF8).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            try
            {
                context.Response.StatusCode = 200;
                context.Response.ContentType = "application/json; charset=utf-8";
                var err = JsonSerializer.Serialize(new ApiResult { Ok = false, Message = "服务器内部错误：" + ex.Message }, CookiePoolManager.ApiJson);
                await context.Response.WriteAsync(err, Encoding.UTF8).ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    private static long ReadUid(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("uid", out var el))
            {
                if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var v))
                {
                    return v;
                }
                if (el.ValueKind == JsonValueKind.String && long.TryParse(el.GetString(), out var v2))
                {
                    return v2;
                }
            }
        }
        catch
        {
        }
        return 0;
    }
}
