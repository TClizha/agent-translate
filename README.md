# AgentTranslate

轻量级 Windows 原生划词与截图翻译工具（C# / .NET 10 LTS WPF），通过官方标准 `stdio` 协议直接驱动本机已安装的 AI Agent CLI，充分利用现有订阅额度，支持动态拉取模型、纯 C# 矢量 LaTeX 公式渲染与 30 天本地 SQLite 缓存去重。

---

## 核心特性

- **零额外 API Key，多协议 `stdio` 原生直连 + 声明式 JSON 扩展**：
  - **内置 4 大协议驱动（均通过声明式预设加载，零硬编码）**：
    - `acp`：通用 Agent Client Protocol（`stdio` JSON-RPC 2.0），内置 **Antigravity (`agy acp`)**，并原生通吃 Kimi Code、OpenCode、Gemini CLI 等任意 ACP 兼容 CLI。
    - `codex-app-server`：内置 **Codex / ChatGPT (`codex app-server`)**，动态 `model/list` 与文本/图片多模态流式输出。
    - `claude-stream-json`：内置 **Claude Code (`claude -p --input-format stream-json --output-format stream-json --include-partial-messages`)** 双向 NDJSON 流式驱动，原生 Base64 识图。
    - `pi-rpc`：内置 **Pi Coding Agent (`pi --mode rpc --no-session --no-tools`)** 双向 JSONL RPC 驱动，支持动态 `get_available_models`、思考档位与原生 Base64 识图。
  - **12 行 JSON 零代码扩展新 Agent**：无需编写或安装二进制插件；打开「设置 → 📁 预设目录」，按内置模板 `kimi-acp.json.example` 放入任意 `*.json`（也可直接把模板丢给任意 AI 一秒生成）并点「↻ 重载预设」即可无缝接入。
- **应用内版本检测与安全升级**：
  - 自动/手动检测 GitHub Releases 新版本，下载前强制通过同版本 `SHA256SUMS.txt` 校验文件完整性；确认后按运行模式自动分流——安装版拉起新安装向导覆盖升级，绿色便携版替换主程序与许可文件并严格保留 `./data/` 与 `portable.flag`。
- **双热键唤醒唯一置顶浮窗**：
  - 划词翻译（支持单键如 `F3` 或组合键 `Alt+Q`）：无感抓取选中文字并尽力还原原剪贴板支持的格式；未选中文本时仅唤出输入框，默认不自动翻译旧剪贴板内容。
  - 截图翻译（支持单键如 `F4` 或组合键 `Alt+W`）：全虚拟桌面物理像素精准框选，适配 **4K + 1080p 异构 DPI 多屏缩放**。
  - Win11 原生 DWM 圆角细边框、八方向任意拖边缩放、📌 钉住置顶、暗夜细圆角滚动条。
- **学术公式高清矢量渲染（零浏览器内核）**：
  - 内置纯 C# [`WpfMath`](https://github.com/ForNeVeR/wpf-math) 矢量渲染引擎（不拉起 Chromium / WebView2 渲染进程；仅计 WPF 客户端自身不含外部 CLI 子进程时常驻内存约 30–50 MB）。
  - 自动还原或保真 PDF 行内变量（`$v_{Cr,LV}$`）与行间方程（含 `\tag{2.5}` 右对齐编号与多行 `aligned` 推导），支持一键切换 `LaTeX 源码 / 公式渲染` 并复制纯净 LaTeX。
- **性能与额度友好**：
  - **本地 SQLite 去重缓存（默认 30 天滑动保留）**：空白归一化 SHA-256 去重、命中后 < 5ms 瞬弹且不消耗模型额度；每次命中刷新访问时间（滑动续命），启动时清理过期条目与孤立缩略图，可随时在设置中一键清空。
  - **双引擎热池 + SWR 模型缓存**：切换后端 0ms 先加载本地缓存模型表并在后台静默刷新最新列表；非活跃后端连续空闲 15 分钟自动释放进程。
  - **空闲 5 分钟后台自动轮转会话**：贴合云端显存 KV Cache 有效期，避免长期空闲后重复 Prefill 过期历史。
  - **防误选默认模型机制**：在设置窗指定默认启动后端及每个后端的默认模型/思考档位；浮窗下拉切换仅当前会话临时生效，重启后自动回落默认。

---

## 合规与隐私说明

> **本项目严格定位为单机个人交互式桌面 UI 客户端。**
> - **官方 CLI 直连与自定义预设信任边界**：仅通过官方公开的本地 `stdio` 协议（ACP / Codex App Server / Claude `stream-json` / Pi `rpc`）调用用户本机已安装且未修改的官方 CLI 二进制。自定义 JSON 预设具备配置并启动本机可执行程序与参数的能力，因此**禁止覆盖内置 ID、禁止直接调用系统 Shell/脚本解释器及 UNC 路径，导入后默认禁用且首次启用前必须由你逐项核对可执行路径、参数与隔离目录后确认信任**（修改预设内容后需重新确认）。
> - **零反代、零凭证窃取**：**绝不**提取、缓存或转发任何 OAuth Token / 登录凭证；**绝不**监听或暴露任何本地 HTTP / OpenAI 兼容反代端口（如 `/v1/chat/completions`）。
> - **交互边界与网络访问**：正式桌面客户端**不执行**无人值守批量翻译队列或自动并发刷量；除翻译交互外，客户端会在后台执行轻量级的 CLI 连接预热（仅限内置或已信任预设）、切换后端后的模型列表静默刷新、空闲 5 分钟后的会话重置，以及默认在启动 12 秒后向 GitHub 官方 Releases API 发起一次新版本检查（可在设置中随时关闭，绝不在未经确认的情况下下载或覆盖安装）。
> - **数据流向与本地存储**：
>   - 你触发翻译的选中文本或截图会经本机官方 CLI 发送至对应的云端模型服务（受对应服务商的隐私与使用条款约束）。
>   - 历史缓存数据库（`history.db`）在本地以明文 SQLite 存储原文、译文及最大边长 420px 的截图缩略图；Codex 截图翻译会短暂写入 `%TEMP%\AgentTranslate\tmp_images\` 并在完成后立即删除（应用启动时也会清扫异常崩溃残留）。
>   - 若需彻底清除历史记录，请在设置窗点击「清空缓存」或直接删除数据目录。

---

## 前置要求

- **操作系统**：Windows 10 / Windows 11 (x64)
- **后端 CLI（至少安装并登录其一，或通过 `providers/*.json` 接入其它兼容 CLI）**：
  - **Antigravity CLI (`agy`)**、**OpenAI Codex CLI (`codex`)**、**Claude Code CLI (`claude`)** 或 **Pi (`pi`)**。
  - 其余兼容 ACP（如 Kimi Code / OpenCode / Gemini CLI）的官方 CLI，可在设置页点击「📁 预设目录」参考 `kimi-acp.json.example` 放入 12 行 JSON 预设即可启用。

---

## 下载与安装（Release 提供双版本）

前往 [GitHub Releases](../../releases) 下载：

1. **用户级安装包（`AgentTranslate-v0.2.0-win-x64-setup.exe`）**
   - 固定用户级安装（免管理员权限、不弹 UAC），默认安装到 `%LOCALAPPDATA%\Programs\AgentTranslate`。
   - 自包含 .NET 10 LTS 桌面运行时（用户无需额外安装 .NET Runtime，仍需自行安装官方 CLI）。
   - 支持创建桌面快捷方式与当前用户级开机自启；卸载时保留用户历史数据目录（如需彻底删除可手动清理 `%LOCALAPPDATA%\AgentTranslate`）。
2. **绿色免安装版（`AgentTranslate-v0.2.0-win-x64-portable.zip`）**
   - 自包含 .NET 10 LTS 单文件运行包，无需额外安装 .NET Runtime（仍需自行安装官方 CLI）。
   - 压缩包内置 `portable.flag`：所有配置、SQLite 历史缓存与缩略图均保存在同级 `data/` 目录。
   - *说明*：.NET 单文件自解压原生依赖（如 `e_sqlite3.dll`）会按微软标准机制缓存在系统 `%TEMP%\.net\` 目录；如在便携版手动勾选过开机自启，移除前请在设置里取消勾选。

---

## 从源码构建与打包

需要 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)（打包安装包另需 [Inno Setup 6](https://jrsoftware.org/isinfo.php)）：

```powershell
# 构建 Release
dotnet build src/TranslateApp/TranslateApp.csproj -c Release

# 运行单元测试（不含需真实 CLI 的 Live 集成测试）
dotnet test tests/TranslateApp.Tests/TranslateApp.Tests.csproj -c Release

# 依赖漏洞审计
dotnet list src/TranslateApp/TranslateApp.csproj package --vulnerable --include-transitive

# 一键本地打包（绿色便携 ZIP + 用户级安装包 EXE + SHA256SUMS.txt）
pwsh -File scripts/build-release.ps1 -Version 0.2.0

# 如仅需构建绿色便携版（无 Inno Setup 环境）
pwsh -File scripts/build-release.ps1 -Version 0.2.0 -PortableOnly
```

---

## 第三方许可

本项目源码采用 [MIT License](./LICENSE)。发布的 Windows 自包含二进制分发包附带 Microsoft .NET 10.0.16 / WPF 运行时（适用 Microsoft .NET Library License、MIT License 及 Windows SDK License）、第三方开源组件与数学字体的完整许可声明，详见 [`THIRD-PARTY-NOTICES.txt`](./THIRD-PARTY-NOTICES.txt) 及 [`licenses/`](./licenses/) 目录。

---

## 路线图

- **v0.1.0**：Antigravity ACP + Codex App Server 双引擎、单例置顶流式浮窗、多屏高 DPI 截图、WpfMath 公式渲染、本地 SQLite 缓存、便携版与用户级安装包。
- **v0.2.0**：声明式 JSONC Provider 预设架构（`providers/*.json`）、通用 `acp` / `codex-app-server` / `claude-stream-json` / `pi-rpc` 四协议驱动（底层共享 `StdioProcessPipe`）、动态多后端设置面板、以及带 `SHA256SUMS.txt` 校验的 GitHub Releases 应用内升级。
