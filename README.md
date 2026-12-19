# BililiveRecorder CookiePool 分发版（基于 v2.20.0 Shell 版）

这是对 **BililiveRecorder v2.20.0 Shell（Win x64）** 的增强分发版，在原版基础上增加了：

1. **多账号 Cookie 池**：按 `DedeUserID` 导入/覆盖/新增账号；当前账号被 B 站风控（-352）或失效（-101）时自动切换到下一个可用账号，并恢复后自动探测切回。
2. **批量房间信息与开播状态**：不再逐个调用 `getInfoByRoom`，改用免登录的 `get_status_info_by_uids` / `room_init` 批量接口（对齐 danmakus 做法），上百个房间秒级刷新且不触发风控。
3. **弹幕连接限速与降级**：弹幕鉴权（`getDanmuInfo`）全局串行排队（约 1.5~2.5 秒/房间）；`getDanmuInfo` 返回 -352 后进入 5 分钟冷却，期间自动改用 `getConf` 兜底获取 token 与服务器列表，避免上百个房间同时撞接口触发整批 352。
4. **取流失败自动换号**：启动录制时取流接口 `getRoomPlayInfo` 返回 -352/-101 会上报并触发 Cookie 池切换。
5. **取流连接失败快速重试**：CDN 连接超时/被取消（例如 `TaskCanceledException` 握手超时）后，不再固定等 6 秒才重试；
   失败后 60 秒内最多 3 次可立刻重试，显著缩短开播后首次录制的等待时间。

## 目录结构

```
BililiveRecorder-CookiePool-v2.20.0/
├─ runtime/                    ← 可直接使用的分发包（首次启动会让你选录制目录）
│  ├─ BililiveRecorder.Shell.exe
│  ├─ host/                    录制宿主（已打补丁的原版宿主 + CookiePool 模块）
│  ├─ runtimes/
│  ├─ ico.ico
│  └─ 使用说明.txt
├─ src/
│  ├─ CookiePool/              新增模块源码（BililiveRecorder.CookiePool）
│  ├─ Patcher/                 Mono.Cecil 打补丁工具源码
│  └─ original/                原始未打补丁的 Core.dll / Web.dll / Cli.deps.json（供重复构建）
├─ build/                      patchdeps.ps1 等构建辅助脚本
└─ build.bat                   一键重新构建脚本
```

## 使用方式

直接双击 `runtime\BililiveRecorder.Shell.exe` 即可。首次启动会让你选择录制目录（选择后写入 `runtime\path.json`），配置与 `cookie-pool.json` 都会生成在该目录里。

- 界面：打开后进入「设置 → 高级设置 → Cookie」，即可看到「多账号 Cookie 池」面板。
- 导入：粘贴 Cookie（可多行批量，必须包含 `DedeUserID` 与 `SESSDATA`），已存在 UID 覆盖，新 UID 新增。
- 旧版单 Cookie 配置会自动迁移为账号池中的第一个账号。

## 运行要求

- Windows 10 1607+ / Windows 11 x64（宿主为 .NET 8 自包含发布，无需另装 .NET）
- WebView2 运行时（缺省时外壳会退化为系统浏览器打开界面）

## 重新构建（可选）

需要 .NET 8 SDK（`dotnet` 在 PATH 中）。在分发目录执行：

```bat
build.bat
```

或指定原版目录：

```bat
build.bat "D:\BililiveRecorder-v2.20.0-Shell-win-x64\BililiveRecorder-v2.20.0-Shell-win-x64"
```

构建流程：编译 `CookiePool` → 编译 `Patcher` → 对 `src\original` 的原始 DLL 打补丁 → 生成带 `CookiePool` 依赖的 `Cli.deps.json` → 拷贝到 `runtime\host`。

> 注意：打补丁的锚点基于 BililiveRecorder 2.20.0。如果原版升级到其他版本，`Patcher` 会报 `找不到补丁锚点`，需要适配新版本。

## 声明

- 本仓库是**第三方增强分发**，与原版项目及其维护者无隶属关系，使用与分发请遵循原版许可证。
- 请勿将包含真实 Cookie 的 `config.json` / `cookie-pool.json` 提交到任何公开仓库。

## 与上游原版的关系

- 本分发版**不是**上游官方版本，只是基于 2.20.0 Shell 二进制打补丁的第三方增强分发。
- 原版文件备份在本项目外（原安装目录的 `cookiepool-orig-backup\`），`src\original` 即为未修改的原始 DLL，可用于还原或重复构建。
- 上游项目：https://github.com/BililiveRecorder/BililiveRecorder

## 与上游仓库的关系

- 上游客服端源码仓库：**https://github.com/BililiveRecorder/BililiveRecorder**（本仓库的父仓库）
- 本账号对其的 fork：**https://github.com/lanyinghg/BililiveRecorder**（`dev` 分支为上游代码）
- 本仓库发布的是该 fork 的**增强分发版**（基于 v2.20.0 Shell 二进制打补丁），不修改上游 `dev` 源码。
- 发行版本：**v2.20.0-cookiepool.2**（见 Releases 中的 zip 包）
