# AgentTranslate

轻量级 Windows 原生划词与截图翻译工具（C# / .NET 10 LTS WPF），通过官方标准 `stdio` 协议按需直连本机已安装的本地 AI Agent CLI，支持动态拉取模型、纯 C# 矢量 LaTeX 公式渲染、30 天本地 SQLite 缓存去重与 SHA-256 校验安全升级。

> ⚠️ **使用前必读：各 AI 厂商订阅条款（ToS）与风控差异很大** — 仅 **OpenAI Codex (`codex app-server`)** 获官方明文允许本地开源应用复用个人 ChatGPT 订阅；其他后端存在灰区或账号风控，详情请务必先阅读下方 [合规、订阅条款与风险分级说明](#合规订阅条款与风险分级说明)。

---

## 核心特性

- **多协议 `stdio` 原生直连 + 声明式 JSON 扩展**：
  - **内置 4 大协议驱动（均通过声明式预设加载，零硬编码）**：
    - `codex-app-server`（**默认推荐首选**）：内置 **Codex / ChatGPT (`codex app-server`)**，动态 `model/list` 与文本/图片多模态流式输出。
    - `acp`：通用 Agent Client Protocol（`stdio` JSON-RPC 2.0），内置 **Antigravity (`agy acp`)**，并原生通吃 Kimi Code、OpenCode、Gemini CLI 等任意 ACP 兼容 CLI。
    - `claude-stream-json`：内置 **Claude Agent (`claude -p --input-format stream-json --output-format stream-json --include-partial-messages`)** 双向 NDJSON 流式驱动，原生 Base64 识图（默认关闭，需在设置中手动启用）。
    - `pi-rpc`：内置 **Pi Coding Agent (`pi --mode rpc --no-session --no-tools`)** 双向 JSONL RPC 驱动，支持动态 `get_available_models`、思考档位与原生 Base64 识图（默认关闭，需在设置中手动启用）。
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
  - **按需连接 + 全空闲回收**：启动时不静默预热任何 CLI 进程；切换后端优先 0ms 读取本地缓存模型表；连续空闲 15 分钟自动释放所有（含活跃）后端子进程，不用时零驻留。
  - **空闲 5 分钟惰性轮转会话**：贴合云端显存 KV Cache 有效期，仅在下次真实翻译前按需开启新会话，绝不在后台无人操作时主动创建空会话。
  - **防误选默认模型机制**：在设置窗指定默认启动后端及每个后端的默认模型/思考档位；浮窗下拉切换仅当前会话临时生效，重启后自动回落默认。

---

## 合规、订阅条款与风险分级说明

> **本项目严格定位为单机个人交互式桌面 UI 客户端，不提供任何“规避厂商条款”的能力。**
> - **官方 CLI 直连与自定义预设信任边界**：仅通过官方公开的本地 `stdio` 协议（ACP / Codex App Server / Claude `stream-json` / Pi `rpc`）调用用户本机已安装且未修改的官方 CLI 二进制。自定义 JSON 预设具备配置并启动本机可执行程序与参数的能力，因此**禁止覆盖内置 ID、禁止直接调用系统 Shell/脚本解释器及 UNC 路径，导入后默认禁用且首次启用前必须由你逐项核对可执行路径、参数与隔离目录后确认信任**（修改预设内容后需重新确认）。
> - **零反代、零凭证窃取**：**绝不**提取、缓存或转发任何 OAuth Token / 登录凭证；**绝不**调用厂商私有未公开配额接口；**绝不**监听或暴露任何本地 HTTP / OpenAI 兼容反代端口（如 `/v1/chat/completions`）。
> - **零后台无人操作会话**：启动时不预热子进程、空闲 5 分钟仅标记惰性重置（绝不后台静默发 `session/new`）、空闲 15 分钟回收全部 CLI 子进程；默认仅在启动 12 秒后向 GitHub 官方 Releases API 发起一次新版本检查（可在设置中随时关闭，绝不在未经确认的情况下下载或覆盖安装）。
> - **各后端订阅条款与账号风控分级（请务必按需自担风险）**：
>   - 🟢 **Codex / ChatGPT (`codex app-server`)【推荐首选】**：OpenAI 官方文档明确允许本地与开源应用通过 `codex app-server` 使用用户个人 ChatGPT 订阅计划（严禁商业售卖、多人托管共享或无人值守批处理）。
>   - 🟡 **Antigravity (`agy acp`)【条款灰区 · 慎用主力付费号】**：Google 2026-12 条款允许第三方 UI 包装未修改的 `agy acp` 与自定义 Agent（且违规仅停用 Antigravity 服务权限，**不影响 Gmail/Drive 等 Google 主账号**），但同时明文禁止“将 Antigravity 运行时改作外部推理后端的裸模型代理”。将编程 Agent 用于日常桌面翻译处于条款解释灰区，且 Google 实行**每个账号终身仅 1 次自动申诉机会**的严苛策略；追求零风控建议优先使用 Codex，或在 `agy` 中配置自有 `GEMINI_API_KEY` (BYOK)。
>   - 🟠 **Claude Agent (`claude -p stream-json`)【默认关闭 · 政策波动与账号级风控】**：Anthropic 目前虽暂豁免个人登录未修改的 `claude` CLI 二进制使用订阅限额，但曾多次收紧第三方调用策略且保留随时调整或封禁权利；新注册账号、跨区 VPN 或高频调用可能触发自动化风控并导致**整个 Claude.ai 账号被封**，建议优先配合 `ANTHROPIC_API_KEY` 使用。
>   - 🔴 **Pi (`pi --mode rpc`)【默认关闭 · 严禁挂载 Claude/Google 订阅 OAuth】**：Pi 属于第三方多模型 Harness。请**仅在 Pi 中配置官方 API Key（OpenRouter / Anthropic API / Gemini API 等）或 OpenAI 官方授权登录时启用**；**切勿**在 Pi 中通过订阅 OAuth 桥接登录 Claude Pro/Max 或 Google Antigravity/Gemini 个人订阅，该行为明确违反对应厂商 ToS 且已有大量真实永封且申诉被拒案例。
> - **数据流向与本地存储**：
>   - 你触发翻译的选中文本或截图会经本机官方 CLI 发送至对应的云端模型服务（受对应服务商的隐私与使用条款约束）。
>   - 历史缓存数据库（`history.db`）在本地以明文 SQLite 存储原文、译文及最大边长 420px 的截图缩略图；Codex 截图翻译会短暂写入 `%TEMP%\AgentTranslate\tmp_images\` 并在完成后立即删除（应用启动时也会清扫异常崩溃残留）。
>   - 若需彻底清除历史记录，请在设置窗点击「清空缓存」或直接删除数据目录。

---

## 前置要求

- **操作系统**：Windows 10 / Windows 11 (x64)
- **后端 CLI（至少安装并登录其一，或通过 `providers/*.json` 接入其它兼容 CLI）**：
  - **OpenAI Codex CLI (`codex`，推荐首选)**、**Antigravity CLI (`agy`)**、**Claude CLI (`claude`)** 或 **Pi (`pi`)**。
  - 其余兼容 ACP（如 Kimi Code / OpenCode / Gemini CLI）的官方 CLI，可在设置页点击「📁 预设目录」参考 `kimi-acp.json.example` 放入 12 行 JSON 预设即可启用。

---

## 下载与安装（Release 提供双版本）

前往 [GitHub Releases](../../releases) 下载：

1. **用户级安装包（`AgentTranslate-v0.2.1-win-x64-setup.exe`）**
   - 固定用户级安装（免管理员权限、不弹 UAC），默认安装到 `%LOCALAPPDATA%\Programs\AgentTranslate`。
   - 自包含 .NET 10 LTS 桌面运行时（用户无需额外安装 .NET Runtime，仍需自行安装官方 CLI）。
   - 支持创建桌面快捷方式与当前用户级开机自启；卸载时保留用户历史数据目录（如需彻底删除可手动清理 `%LOCALAPPDATA%\AgentTranslate`）。
2. **绿色免安装版（`AgentTranslate-v0.2.1-win-x64-portable.zip`）**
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
pwsh -File scripts/build-release.ps1 -Version 0.2.1

# 如仅需构建绿色便携版（无 Inno Setup 环境）
pwsh -File scripts/build-release.ps1 -Version 0.2.1 -PortableOnly
```

---

## 第三方许可

本项目源码采用 [MIT License](./LICENSE)。发布的 Windows 自包含二进制分发包附带 Microsoft .NET 10.0.16 / WPF 运行时（适用 Microsoft .NET Library License、MIT License 及 Windows SDK License）、第三方开源组件与数学字体的完整许可声明，详见 [`THIRD-PARTY-NOTICES.txt`](./THIRD-PARTY-NOTICES.txt) 及 [`licenses/`](./licenses/) 目录。

---

## 路线图

- **v0.1.0**：Antigravity ACP + Codex App Server 双引擎、单例置顶流式浮窗、多屏高 DPI 截图、WpfMath 公式渲染、本地 SQLite 缓存、便携版与用户级安装包。
- **v0.2.0**：声明式 JSONC Provider 预设架构（`providers/*.json`）、通用 `acp` / `codex-app-server` / `claude-stream-json` / `pi-rpc` 四协议驱动（底层共享 `StdioProcessPipe`）、动态多后端设置面板、以及带 `SHA256SUMS.txt` 校验的 GitHub Releases 应用内升级。
- **v0.2.1**：合规与风控加固——移除启动静默预热与后台无人会话轮转（改为完全按需启动、惰性会话重置与 15 分钟全空闲子进程回收），默认优先推荐 OpenAI Codex，取消 Claude/Pi 自动静默启用并加入分级 ToS 风险知情确认，修正 Anthropic 品牌下拉命名规范并补齐 README 风险分级披露。
