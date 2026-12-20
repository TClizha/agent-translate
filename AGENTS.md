# AgentTranslate

## 项目概述
- **职责**：Windows 轻量本地划词与截图翻译工具（C# .NET 10 LTS WPF），通过声明式 JSON 预设与官方常驻 `stdio` 协议驱动（通用 ACP / Codex App Server / Claude `stream-json` / Pi `rpc`）实现多 Agent 动态拉取模型、纯 C# WpfMath 公式渲染、单例置顶流式浮窗、30 天 SQLite 缓存去重及 GitHub Releases 应用内安全升级。
- **关键词**：`translate`、`AgentTranslate`、`翻译工具`、`划词翻译`、`截图翻译`、`agy acp`、`codex app-server`

## 代码地图
- `src/TranslateApp/App.xaml(.cs)`：单实例入口、全局暗夜样式、按需惰性连接（零开机静默预热）、双全局热键与托盘总控。
- `src/TranslateApp/Services/StdioProcessPipe.cs` & `JsonRpcStdioClient.cs` & `NdjsonStdioClient.cs`：共享防注入 stdio 子进程管道与 JSON-RPC 2.0 / 双向 NDJSON 协议封装。
- `src/TranslateApp/Services/ProviderRegistry.cs` & `GenericAcpEngine.cs` & `CodexAppServerEngine.cs` & `ClaudeStreamJsonEngine.cs` & `PiRpcEngine.cs`：内置与用户 `providers/*.json` 声明式预设加载、校验与四协议驱动。
- `src/TranslateApp/Services/EngineCoordinator.cs` & `UpdateService.cs`：N 引擎按需热池（15 分钟全空闲回收含活跃后端）、5 分钟惰性会话轮转（零后台空会话）、SWR 模型缓存、30 天 SQLite 去重及带 SHA-256 校验的 GitHub Releases 应用内升级。
- `src/TranslateApp/Services/HistoryCacheService.cs` & `SettingsService.cs` & `StartupService.cs`：SQLite (WAL) 去重缓存（安全缩略图文件名约束）、便携模式（`portable.flag` → `./data/`）、SQLite Backup 迁移与路径归属级开机自启。
- `src/TranslateApp/Services/SelectionCaptureService.cs` & `ScreenCaptureHelper.cs` & `MathMarkdownRenderer.cs`：串行无感取词、异构 DPI 多屏截屏与 `WpfMath` 矢量公式渲染。
- `src/TranslateApp/UI/TranslatorPopupWindow.xaml(.cs)` & `RegionCaptureOverlay.xaml(.cs)` & `SettingsWindow.xaml(.cs)`：Win11 原生 DWM 八向缩放单例浮窗、历史抽屉、多屏遮罩与设置窗。
- `installer/AgentTranslate.iss` & `scripts/build-release.ps1` & `.github/workflows/release.yml`：纯用户级免 UAC 安装包、绿色单文件便携版打包脚本与 GitHub Release 自动流水线。
- `THIRD-PARTY-NOTICES.txt` & `licenses/`：第三方开源组件与数学字体再分发许可声明。
- `tests/TranslateApp.Tests/CoreServicesTests.cs`：热键、注入/路径穿越安全护栏、SQLite 缓存、开机自启归属、WpfMath 公式渲染、热池与默认配置隔离测试。

## 验证命令
- `Release 构建`：`dotnet build src/TranslateApp/TranslateApp.csproj -c Release`
- `单元测试`：`dotnet test tests/TranslateApp.Tests/TranslateApp.Tests.csproj -c Release`
- `漏洞审计`：`dotnet list src/TranslateApp/TranslateApp.csproj package --vulnerable --include-transitive`
- `本地全量打包`：`pwsh -File scripts/build-release.ps1 -Version 0.2.1`

## 工程约束与踩坑记录
- **严禁做 HTTP / OpenAI 反代**：严禁暴露 `/v1/chat/completions` 等本地代理端口供第三方工具调用，严禁提取 OAuth Token 或做自动并发轮询；仅允许作为单机个人交互 UI 通过标准 `stdio` 驱动未修改官方二进制。
- **单文件打包与依赖合规**：发布 `PublishSingleFile` 时须开启 `IncludeNativeLibrariesForSelfExtract=true`，并随包分发 `THIRD-PARTY-NOTICES.txt` 与 `licenses/`；发布前必跑 `--vulnerable --include-transitive` 确认 0 高危依赖。
- **WpfMath 缩放基准**：调用 `RenderToGeometry(env, scale: fontSize)` 必须传实际字号而非 `1.0`；渲染前剥离 `\tag{...}` 并右对齐排版。
- **异构 DPI 多屏**：跨不同缩放显示器（如 4K + 1080p）弹出浮窗需用 `MonitorFromPoint` + `GetDpiForMonitor` + `SetWindowPos` 物理坐标落点。
