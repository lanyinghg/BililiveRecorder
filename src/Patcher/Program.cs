using System;
using System.IO;
using System.Linq;
using System.Text;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;

internal static class Program
{
    private static T Need<T>(T? value, string what) where T : class
    {
        if (value == null)
        {
            throw new InvalidOperationException("找不到补丁锚点：" + what + "（宿主版本可能不匹配，本补丁面向 BililiveRecorder 2.20.0）");
        }
        return value;
    }

    private static int Main(string[] args)
    {
        if (args.Length < 3)
        {
            Console.Error.WriteLine("Usage: Patcher <hostDir> <outputDir> <cookiePoolDll>");
            return 1;
        }
        var hostDir = args[0];
        var outDir = args[1];
        var cookiePoolDll = args[2];
        Directory.CreateDirectory(outDir);

        var corePath = Path.Combine(hostDir, "BililiveRecorder.Core.dll");
        var webPath = Path.Combine(hostDir, "BililiveRecorder.Web.dll");
        var coreOut = Path.Combine(outDir, "BililiveRecorder.Core.dll");
        var webOut = Path.Combine(outDir, "BililiveRecorder.Web.dll");
        File.Copy(corePath, coreOut, true);
        File.Copy(webPath, webOut, true);

        // 读取 CookiePool 程序集，确认程序集标识
        using (var cpAsm = AssemblyDefinition.ReadAssembly(cookiePoolDll))
        {
            Console.WriteLine($"CookiePool assembly: {cpAsm.Name.FullName}");
        }

        PatchCore(coreOut);
        PatchWeb(webOut);
        File.Copy(cookiePoolDll, Path.Combine(outDir, Path.GetFileName(cookiePoolDll)), true);
        Console.WriteLine("Patched successfully.");
        return 0;
    }

    private static AssemblyNameReference EnsureCookiePoolRef(ModuleDefinition module)
    {
        var existing = module.AssemblyReferences.FirstOrDefault(r => r.Name == "BililiveRecorder.CookiePool");
        if (existing != null) return existing;
        var r = new AssemblyNameReference("BililiveRecorder.CookiePool", new Version(1, 0, 0, 0))
        {
            PublicKeyToken = Array.Empty<byte>(),
        };
        module.AssemblyReferences.Add(r);
        return r;
    }

    private static TypeReference MakeTypeRef(ModuleDefinition module, AssemblyNameReference scope, string ns, string name)
    {
        return new TypeReference(ns, name, module, scope);
    }

    private static MethodReference MakeStatic(ModuleDefinition module, TypeReference declaring, string name, TypeReference returnType, params TypeReference[] parameters)
    {
        var m = new MethodReference(name, returnType, declaring)
        {
            HasThis = false,
            CallingConvention = MethodCallingConvention.Default,
        };
        foreach (var p in parameters)
        {
            m.Parameters.Add(new ParameterDefinition(p));
        }
        return m;
    }

    private static void PatchCore(string corePath)
    {
        var module = ModuleDefinition.ReadModule(corePath);
        var cpRef = EnsureCookiePoolRef(module);
        var cpManagerRef = MakeTypeRef(module, cpRef, "BililiveRecorder.CookiePool", "CookiePoolManager");
        var globalConfigType = module.GetType("BililiveRecorder.Core.Config.V3.GlobalConfig")
            ?? throw new InvalidOperationException("找不到补丁锚点：GlobalConfig type not found（宿主版本可能不匹配，本补丁面向 BililiveRecorder 2.20.0）");
        var httpApiClientType = module.GetType("BililiveRecorder.Core.Api.Http.HttpApiClient")
            ?? throw new InvalidOperationException("找不到补丁锚点：HttpApiClient type not found（宿主版本可能不匹配，本补丁面向 BililiveRecorder 2.20.0）");
        var roomType = module.GetType("BililiveRecorder.Core.Room")
            ?? throw new InvalidOperationException("找不到补丁锚点：Room type not found（宿主版本可能不匹配，本补丁面向 BililiveRecorder 2.20.0）");

        PatchStreamFailover(module, cpManagerRef, roomType);

        // 1. HttpApiClient.UpdateHttpClient: config.Cookie -> CookiePoolManager.GetActiveCookieForHttp(config)
        var getActiveRef = MakeStatic(module, cpManagerRef, "GetActiveCookieForHttp", module.TypeSystem.String, globalConfigType);
        var update = httpApiClientType.Methods.FirstOrDefault(m => m.Name == "UpdateHttpClient")
            ?? throw new InvalidOperationException("找不到补丁锚点：UpdateHttpClient not found（宿主版本可能不匹配，本补丁面向 BililiveRecorder 2.20.0）");
        var cookieCall = update.Body.Instructions.FirstOrDefault(i =>
            i.OpCode == OpCodes.Callvirt && i.Operand is MethodReference mr && mr.Name == "get_Cookie" && mr.DeclaringType.FullName == "BililiveRecorder.Core.Config.V3.GlobalConfig")
            ?? throw new InvalidOperationException("找不到补丁锚点：get_Cookie call not found in UpdateHttpClient（宿主版本可能不匹配，本补丁面向 BililiveRecorder 2.20.0）");
        cookieCall.OpCode = OpCodes.Call;
        cookieCall.Operand = getActiveRef;
        Console.WriteLine("[Core] UpdateHttpClient get_Cookie -> CookiePoolManager.GetActiveCookieForHttp");

        // 2. HttpApiClient.<FetchAsTextAsync>d__23.MoveNext: analyze API response text with uid
        var analyzeRef = MakeStatic(module, cpManagerRef, "AnalyzeApiResponse", module.TypeSystem.Void, module.TypeSystem.Int64, module.TypeSystem.String, module.TypeSystem.String);
        var getUidRef = new MethodReference("GetUid", module.TypeSystem.Int64, httpApiClientType)
        {
            HasThis = true,
            CallingConvention = MethodCallingConvention.Default,
        };
        TypeDefinition? stateMachine = null;
        MethodDefinition? moveNext = null;
        foreach (var nested in httpApiClientType.NestedTypes)
        {
            if (!nested.Name.Contains("FetchAsTextAsync")) continue;
            var mn = nested.Methods.FirstOrDefault(m => m.Name == "MoveNext");
            if (mn != null && mn.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldstr && (i.Operand as string) == "\"code\":-352"))
            {
                stateMachine = nested;
                moveNext = mn;
                break;
            }
        }
        if (stateMachine == null || moveNext == null)
        {
            throw new InvalidOperationException("FetchAsTextAsync state machine MoveNext not found");
        }
        moveNext.Body.SimplifyMacros();
        var anchor = moveNext.Body.Instructions.First(i => i.OpCode == OpCodes.Ldstr && (i.Operand as string) == "\"code\":-352");
        var urlField = stateMachine.Fields.FirstOrDefault(f => f.Name == "url")
            ?? throw new InvalidOperationException("找不到补丁锚点：url field not found in FetchAsTextAsync state machine（宿主版本可能不匹配，本补丁面向 BililiveRecorder 2.20.0）");
        var il = moveNext.Body.GetILProcessor();
        // 栈上已有原始 text（供后续 IndexOf 使用）；再压入 this.GetUid(), text, stateMachine.url 供分析回调
        var thisVar = moveNext.Body.Variables[1];
        var textVar = moveNext.Body.Variables[3];
        il.InsertBefore(anchor, Instruction.Create(OpCodes.Ldloc, thisVar));
        il.InsertBefore(anchor, Instruction.Create(OpCodes.Call, getUidRef));
        il.InsertBefore(anchor, Instruction.Create(OpCodes.Ldloc, textVar));
        il.InsertBefore(anchor, Instruction.Create(OpCodes.Ldarg_0));
        il.InsertBefore(anchor, Instruction.Create(OpCodes.Ldfld, urlField));
        il.InsertBefore(anchor, Instruction.Create(OpCodes.Call, analyzeRef));
        // 主接口 getDanmuInfo 返回 -352 时，用 getConf 兜底文本替换（RewriteDanmakuInfoResponse(uid, text, url) 返回 string）
        var rewriteRef = MakeStatic(module, cpManagerRef, "RewriteDanmakuInfoResponse", module.TypeSystem.String, module.TypeSystem.Int64, module.TypeSystem.String, module.TypeSystem.String);
        // 栈上此时是 text；压 uid, text, url 调用并 stloc textVar
        il.InsertBefore(anchor, Instruction.Create(OpCodes.Stloc, textVar)); // 弹出原 text 存入 textVar
        il.InsertBefore(anchor, Instruction.Create(OpCodes.Ldloc, thisVar));
        il.InsertBefore(anchor, Instruction.Create(OpCodes.Call, getUidRef));
        il.InsertBefore(anchor, Instruction.Create(OpCodes.Ldloc, textVar));
        il.InsertBefore(anchor, Instruction.Create(OpCodes.Ldarg_0));
        il.InsertBefore(anchor, Instruction.Create(OpCodes.Ldfld, urlField));
        il.InsertBefore(anchor, Instruction.Create(OpCodes.Call, rewriteRef));
        il.InsertBefore(anchor, Instruction.Create(OpCodes.Stloc, textVar));
        il.InsertBefore(anchor, Instruction.Create(OpCodes.Ldloc, textVar));
        moveNext.Body.OptimizeMacros();
        Console.WriteLine("[Core] FetchAsTextAsync.MoveNext -> AnalyzeApiResponse + RewriteDanmakuInfoResponse");

        // 2a2. DanmakuClient.<ConnectAsync>d__21.MoveNext: 在 GetDanmakuServerAsync 之前调用 CookiePoolManager.BeforeGetDanmakuServer()，
        //      由管理器统一决定：冷却中直接给 getConf 兜底（或串行排队），避免大量房间同时撞 getDanmuInfo 触发 -352。
        var dmClientType = module.GetType("BililiveRecorder.Core.Api.Danmaku.DanmakuClient")
            ?? throw new InvalidOperationException("找不到补丁锚点：DanmakuClient type not found（宿主版本可能不匹配，本补丁面向 BililiveRecorder 2.20.0）");
        var beforeGetRef = MakeStatic(module, cpManagerRef, "BeforeGetDanmakuServer", module.TypeSystem.Void);
        var acquireRef = MakeStatic(module, cpManagerRef, "AcquireDanmakuSlot", module.TypeSystem.Void);
        MethodDefinition? connectMoveNext = null;
        foreach (var nested in dmClientType.NestedTypes)
        {
            if (!nested.Name.Contains("ConnectAsync")) continue;
            var mn = nested.Methods.FirstOrDefault(m => m.Name == "MoveNext");
            if (mn != null && mn.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "GetDanmakuServerAsync"))
            {
                connectMoveNext = mn;
                break;
            }
        }
        if (connectMoveNext == null)
        {
            throw new InvalidOperationException("DanmakuClient ConnectAsync MoveNext not found");
        }
        connectMoveNext.Body.SimplifyMacros();
        var getDmCall = connectMoveNext.Body.Instructions.First(i => i.Operand is MethodReference mr && mr.Name == "GetDanmakuServerAsync");
        var ilDm = connectMoveNext.Body.GetILProcessor();
        // 定位 GetDanmakuServerAsync 之前序列的中间位置：在 apiClient ldfld 之后、roomId ldfld 之前插：
        // 栈上已有 this（apiClient），直接 call BeforeGetDanmakuServer()? 不行——无参静态调用不需要栈值，放在任意栈空处即可。
        // 这里在 seqStart(ldloc.1) 之前插入：AcquireDanmakuSlot() + BeforeGetDanmakuServer()
        var seqStart = getDmCall.Previous?.Previous;
        if (seqStart == null) throw new InvalidOperationException("seq start not found before GetDanmakuServerAsync");
        ilDm.InsertBefore(seqStart, Instruction.Create(OpCodes.Call, acquireRef));
        ilDm.InsertBefore(seqStart, Instruction.Create(OpCodes.Call, beforeGetRef));
        connectMoveNext.Body.OptimizeMacros();
        Console.WriteLine("[Core] DanmakuClient.ConnectAsync -> BeforeGetDanmakuServer + AcquireDanmakuSlot");

        // 2b. FetchAsTextAsync.MoveNext: 对 getInfoByRoom 响应，用批量状态缓存重写（RewriteRoomInfoResponse(text, url)）
        var rewriteRoomRef = MakeStatic(module, cpManagerRef, "RewriteRoomInfoResponse", module.TypeSystem.String, module.TypeSystem.String, module.TypeSystem.String);
        // 复用上面 il / anchor / textVar / urlField（此时 anchor 仍是 ldstr "\"code\":-352"，循环里每次 moveNext 已 OptimizeMacros）
        var anchorRoom = moveNext.Body.Instructions.First(i => i.OpCode == OpCodes.Ldstr && (i.Operand as string) == "\"code\":-352");
        var ilRoom = moveNext.Body.GetILProcessor();
        // 栈顶已经是 text（局部变量 textVar 与栈值相同）；直接压 url → RewriteRoomInfoResponse → stloc textVar → ldloc
        ilRoom.InsertBefore(anchorRoom, Instruction.Create(OpCodes.Ldarg_0));
        ilRoom.InsertBefore(anchorRoom, Instruction.Create(OpCodes.Ldfld, urlField));
        ilRoom.InsertBefore(anchorRoom, Instruction.Create(OpCodes.Call, rewriteRoomRef));
        ilRoom.InsertBefore(anchorRoom, Instruction.Create(OpCodes.Stloc, textVar));
        ilRoom.InsertBefore(anchorRoom, Instruction.Create(OpCodes.Ldloc, textVar));
        moveNext.Body.OptimizeMacros();
        Console.WriteLine("[Core] FetchAsTextAsync.MoveNext -> CookiePoolManager.RewriteRoomInfoResponse(text, url)");

        // 3a. Room.CreateAndStartNewRecordTask 的异步 lambda：catch 里如果 ex 是 -352/-101 的 B 站 API 错误，上报取流失效
        var reportFromExRef = MakeStatic(module, cpManagerRef, "ReportStreamFailureFromException", module.TypeSystem.Void, module.TypeSystem.Object);
        MethodDefinition? startLambdaMoveNext = null;
        foreach (var display in roomType.NestedTypes)
        {
            foreach (var nested in display.NestedTypes)
            {
                if (!nested.Name.Contains("CreateAndStartNewRecordTask")) continue;
                var mn = nested.Methods.FirstOrDefault(m => m.Name == "MoveNext");
                if (mn != null && mn.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldstr && (i.Operand as string) == "启动录制出错"))
                {
                    startLambdaMoveNext = mn;
                    break;
                }
            }
            if (startLambdaMoveNext != null) break;
        }
        if (startLambdaMoveNext == null)
        {
            throw new InvalidOperationException("CreateAndStartNewRecordTask lambda MoveNext not found");
        }
        startLambdaMoveNext.Body.SimplifyMacros();
        // 在 catch 块真正开始（newobj DisplayClass110_1 之后）插：ldloc.s ex; call ReportStreamFailureFromException
        var startWarnLdstr = startLambdaMoveNext.Body.Instructions.First(i => i.OpCode == OpCodes.Ldstr && (i.Operand as string) == "启动录制出错");
        var exInstr = startWarnLdstr.Previous; // ldloc.s / ldloc
        if (exInstr == null || (exInstr.OpCode != OpCodes.Ldloc_S && exInstr.OpCode != OpCodes.Ldloc))
        {
            throw new InvalidOperationException("ex local load not found before 启动录制出错");
        }
        var exVar = (VariableDefinition)exInstr.Operand;
        // 找到 catch handler 的第一条指令：exInstr 往上找 null 之前的 stloc（stloc.s exVar）
        var catchFirst = startLambdaMoveNext.Body.Instructions.First(i => (i.OpCode == OpCodes.Stloc_S || i.OpCode == OpCodes.Stloc) && i.Operand == exVar);
        var ilStart = startLambdaMoveNext.Body.GetILProcessor();
        var insertBefore = catchFirst.Next; // 紧跟在 stloc ex 之后（栈为空）
        // 插入：ldloc ex; call ReportStreamFailureFromException
        ilStart.InsertBefore(insertBefore, Instruction.Create(OpCodes.Ldloc, exVar));
        ilStart.InsertBefore(insertBefore, Instruction.Create(OpCodes.Call, reportFromExRef));
        startLambdaMoveNext.Body.OptimizeMacros();
        Console.WriteLine("[Core] Room.CreateAndStartNewRecordTask catch -> CookiePoolManager.ReportStreamFailureFromException(ex)");

        // 3b. Room.DanmakuClient_StatusChanged: after quick disconnect warning, report suspected risk
        var suspectRef = MakeStatic(module, cpManagerRef, "ReportSuspectedDanmakuRisk", module.TypeSystem.Void, module.TypeSystem.String);
        var statusChanged = roomType.Methods.FirstOrDefault(m => m.Name == "DanmakuClient_StatusChanged")
            ?? throw new InvalidOperationException("找不到补丁锚点：DanmakuClient_StatusChanged not found（宿主版本可能不匹配，本补丁面向 BililiveRecorder 2.20.0）");
        statusChanged.Body.SimplifyMacros();
        var warnLdstr = statusChanged.Body.Instructions.FirstOrDefault(i => i.OpCode == OpCodes.Ldstr && (i.Operand as string)?.Contains("弹幕服务器连续快速断开") == true)
            ?? throw new InvalidOperationException("找不到补丁锚点：quick disconnect warning ldstr not found（宿主版本可能不匹配，本补丁面向 BililiveRecorder 2.20.0）");
        var warnCall = statusChanged.Body.Instructions
            .SkipWhile(i => i != warnLdstr)
            .FirstOrDefault(i => i.OpCode == OpCodes.Callvirt && i.Operand is MethodReference mr && mr.Name == "Warning" && mr.DeclaringType.FullName == "Serilog.ILogger")
            ?? throw new InvalidOperationException("找不到补丁锚点：quick disconnect warning call not found（宿主版本可能不匹配，本补丁面向 BililiveRecorder 2.20.0）");
        var il2 = statusChanged.Body.GetILProcessor();
        var ldstrReason = Instruction.Create(OpCodes.Ldstr, "弹幕服务器连续快速断开（连上即断）");
        var callSuspect = Instruction.Create(OpCodes.Call, suspectRef);
        il2.InsertAfter(warnCall, ldstrReason);
        il2.InsertAfter(ldstrReason, callSuspect);
        statusChanged.Body.OptimizeMacros();
        Console.WriteLine("[Core] Room.DanmakuClient_StatusChanged -> CookiePoolManager.ReportSuspectedDanmakuRisk");

        var newCore = corePath + ".new";
        module.Write(newCore);
        module.Dispose();
        File.Move(newCore, corePath, true);
    }

    private static void PatchStreamFailover(ModuleDefinition module, TypeReference cpManagerRef, TypeDefinition roomType)
    {
        // 取流失败后快速恢复：
        //  在 Room.<CreateAndStartNewRecordTask> 的 catch 里调用 NoteStreamFailure()（允许下一次重试不等待）。
        //  在 Room.RestartAfterRecordTaskFailedAsync 的 Task.Delay(delay, ct) 前调用 AdjustRetryDelay(delay)，
        //  快速重试预算内返回 0（跳过 6 秒），并消耗预算（60 秒内最多 3 次）。
        PatchRoomFastRetry(module, cpManagerRef, roomType);
    }

    private static void PatchRoomFastRetry(ModuleDefinition module, TypeReference cpManagerRef, TypeDefinition roomType)
    {
        var noteRef = MakeStatic(module, cpManagerRef, "NoteStreamFailure", module.TypeSystem.Void);
        var adjustRef = MakeStatic(module, cpManagerRef, "AdjustRetryDelay", module.TypeSystem.Int32, module.TypeSystem.Int32);

        // 1) CreateAndStartNewRecordTask lambda catch -> NoteStreamFailure()
        MethodDefinition? lambdaMoveNext = null;
        foreach (var display in roomType.NestedTypes)
        {
            foreach (var nested in display.NestedTypes)
            {
                if (!nested.Name.Contains("CreateAndStartNewRecordTask")) continue;
                var mn = nested.Methods.FirstOrDefault(m => m.Name == "MoveNext");
                if (mn != null && mn.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldstr && (i.Operand as string) == "启动录制出错"))
                {
                    lambdaMoveNext = mn;
                    break;
                }
            }
            if (lambdaMoveNext != null) break;
        }
        if (lambdaMoveNext == null)
        {
            throw new InvalidOperationException("找不到补丁锚点：CreateAndStartNewRecordTask lambda MoveNext not found");
        }
        lambdaMoveNext.Body.SimplifyMacros();
        var warnLdstr = lambdaMoveNext.Body.Instructions.First(i => i.OpCode == OpCodes.Ldstr && (i.Operand as string) == "启动录制出错");
        var exInstr = warnLdstr.Previous!;
        var exVar = exInstr.Operand as VariableDefinition;
        if (exVar == null)
        {
            var idx = exInstr.OpCode == OpCodes.Ldloc_0 ? 0 : exInstr.OpCode == OpCodes.Ldloc_1 ? 1 : exInstr.OpCode == OpCodes.Ldloc_2 ? 2 : 3;
            exVar = lambdaMoveNext.Body.Variables[idx];
        }
        var stEx = lambdaMoveNext.Body.Instructions.FirstOrDefault(i => (i.OpCode == OpCodes.Stloc_S || i.OpCode == OpCodes.Stloc) && i.Operand == exVar)
            ?? throw new InvalidOperationException("找不到补丁锚点：catch ex store not found");
        var il1 = lambdaMoveNext.Body.GetILProcessor();
        il1.InsertBefore(stEx.Next!, Instruction.Create(OpCodes.Call, noteRef));
        lambdaMoveNext.Body.OptimizeMacros();
        Console.WriteLine("[Core] Room.CreateAndStartNewRecordTask catch -> CookiePoolManager.NoteStreamFailure");

        // 2) RestartAfterRecordTaskFailedAsync: Task.Delay(delay, ct) -> Task.Delay(AdjustRetryDelay(delay), ct)
        MethodDefinition? restartMoveNext = null;
        foreach (var nested in roomType.NestedTypes)
        {
            if (!nested.Name.Contains("RestartAfterRecordTaskFailedAsync") || !nested.Name.Contains("d__")) continue;
            var mn = nested.Methods.FirstOrDefault(m => m.Name == "MoveNext");
            if (mn != null && mn.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "Delay"))
            {
                restartMoveNext = mn;
                break;
            }
        }
        if (restartMoveNext == null)
        {
            throw new InvalidOperationException("找不到补丁锚点：RestartAfterRecordTaskFailedAsync MoveNext not found");
        }
        restartMoveNext.Body.SimplifyMacros();
        var delayCall = restartMoveNext.Body.Instructions.First(i => i.Operand is MethodReference mr && mr.Name == "Delay")
            ?? throw new InvalidOperationException("找不到补丁锚点：Task.Delay call not found");
        var il2 = restartMoveNext.Body.GetILProcessor();
        // 调用点形态：ldloc delay; ldloc.1; ldfld ct; call Task.Delay(int, CancellationToken)
        // 在 ct 加载前插入 AdjustRetryDelay：此时栈上只有 delay(int)。
        var ctLoad = delayCall.Previous;      // 期望形态：ldloc.1 ; ldfld ct ; call Delay
        if (ctLoad == null || ctLoad.OpCode != OpCodes.Ldfld)
        {
            // 有些形态是：ldloc.1; ldfld ct 之前还有一句；则回退到“skip ct load 起始的 ldloc.1”
            throw new InvalidOperationException("找不到补丁锚点：Task.Delay ct load not found");
        }
        var ctStart = ctLoad.Previous;        // ldloc.1 (this)
        if (ctStart == null)
        {
            throw new InvalidOperationException("找不到补丁锚点：Task.Delay ct start not found");
        }
        il2.InsertBefore(ctStart, Instruction.Create(OpCodes.Call, adjustRef));
        restartMoveNext.Body.OptimizeMacros();
        Console.WriteLine("[Core] Room.RestartAfterRecordTaskFailedAsync Task.Delay -> AdjustRetryDelay(delay)");
    }

    private static void PatchWeb(string webPath)
    {
        var module = ModuleDefinition.ReadModule(webPath);
        var cpRef = EnsureCookiePoolRef(module);
        var bridgeRef = MakeTypeRef(module, cpRef, "BililiveRecorder.CookiePool", "CookiePoolWebBridge");
        var startupType = module.GetType("BililiveRecorder.Web.Startup")
            ?? throw new InvalidOperationException("找不到补丁锚点：Startup type not found（宿主版本可能不匹配，本补丁面向 BililiveRecorder 2.20.0）");
        var configure = startupType.Methods.FirstOrDefault(m => m.Name == "Configure" && m.HasBody)
            ?? throw new InvalidOperationException("找不到补丁锚点：Startup.Configure not found（宿主版本可能不匹配，本补丁面向 BililiveRecorder 2.20.0）");
        var appBuilderType = configure.Parameters[0].ParameterType;
        var useCookiePoolRef = MakeStatic(module, bridgeRef, "UseCookiePool", appBuilderType, appBuilderType);

        configure.Body.SimplifyMacros();
        var useWs = configure.Body.Instructions.FirstOrDefault(i =>
            (i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt) && i.Operand is MethodReference mr && mr.Name == "UseWebSockets")
            ?? throw new InvalidOperationException("找不到补丁锚点：UseWebSockets call not found（宿主版本可能不匹配，本补丁面向 BililiveRecorder 2.20.0）");
        var popAfter = useWs.Next;
        if (popAfter == null || popAfter.OpCode != OpCodes.Pop)
        {
            throw new InvalidOperationException("Expected pop after UseWebSockets");
        }
        var il = configure.Body.GetILProcessor();
        var ldarg1 = Instruction.Create(OpCodes.Ldarg, configure.Parameters[0]);
        var call = Instruction.Create(OpCodes.Call, useCookiePoolRef);
        var pop = Instruction.Create(OpCodes.Pop);
        il.InsertAfter(popAfter, ldarg1);
        il.InsertAfter(ldarg1, call);
        il.InsertAfter(call, pop);
        configure.Body.OptimizeMacros();
        Console.WriteLine("[Web] Startup.Configure -> CookiePoolWebBridge.UseCookiePool");

        // Modify embedded ui/index.html to include cookiepool.js
        var resName = "BililiveRecorder.Web.ui.index.html";
        var res = module.Resources.FirstOrDefault(r => r.Name == resName) as EmbeddedResource
            ?? throw new InvalidOperationException("Embedded resource not found: " + resName);
        var bytes = res.GetResourceData();
        var html = Encoding.UTF8.GetString(bytes);
        if (!html.Contains("cookiepool.js"))
        {
            if (!html.Contains("</body>"))
            {
                throw new InvalidOperationException("</body> not found in ui/index.html");
            }
            html = html.Replace("</body>", "<script src=\"./cookiepool.js\"></script>\n</body>");
            var attrs = res.Attributes;
            module.Resources.Remove(res);
            module.Resources.Add(new EmbeddedResource(resName, attrs, Encoding.UTF8.GetBytes(html)));
            Console.WriteLine("[Web] Embedded ui/index.html patched with cookiepool.js script");
        }
        else
        {
            Console.WriteLine("[Web] Embedded ui/index.html already contains cookiepool.js");
        }

        var newWeb = webPath + ".new";
        module.Write(newWeb);
        module.Dispose();
        File.Move(newWeb, webPath, true);
    }
}
