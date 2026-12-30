# DeepSeek Harness for Visual Studio

[English](README.md) · **中文** · [在 Marketplace 安装](https://marketplace.visualstudio.com/items?itemName=VSworder.deepseek-harness-vs) · [下载 0.3.0 VSIX](https://github.com/VSworder/deepseek-harness-visual-studio/releases/download/v0.3.0/DeepSeekHarness.VisualStudio-0.3.0.vsix) · [更新记录](CHANGELOG.md)

**改了 `Parse(int)`，解决方案里哪些地方会受影响？** 在 Visual Studio 里选中这个重载的声明，把下面这句话发给 DeepSeek Harness（DSH）。

> 查找所选重载的引用，按项目分组。打开一个调用点，解释传进来的值是从哪儿来的。先不要改代码。

DSH 可以请 VS 区分 `Parse(int)` 和 `Parse(string)`，直接把你带到调用整数重载的那一行。决定怎么改之后，再让 DSH 提出修改。你可以在 VS 原生差异窗口逐行核对受支持的编辑，附上理由拒绝，或接受后继续走 DSH 的权限检查。

[启动会话](#启动会话) · [验证审阅](#试着拒绝一次写入) · [15 个 MCP 工具](#mcp-工具) · [从自己的终端启动](#从自己的终端启动) · [排查问题](#排查问题)

这是独立开发的非官方社区扩展，与 DeepSeek 没有隶属关系。适用于 Windows x64 版 **Visual Studio**。

## 启动会话

两代 VS 共用一个安装包，需要 .NET Framework 4.8。DSH 服务在下表所列的终端里运行，默认用浏览器打开 DSH Web。

| Visual Studio | 启动位置 | [实测版本](docs/testing.md) |
| --- | --- | --- |
| 2022 17.14 | 独立控制台 | 17.14 |
| 2026 18.10 及更高的 18.x 版本 | VS 内置终端标签页 | 18.13 |

> **从旧版升级到 0.3.0** 请先停止相关会话，一起更新装有扩展的常规 VS 实例。旧实例启动时可能覆盖共享的插件文件。如果还单独装过 `dsh-plugin-vs-gate`，请在对应的 profile 里[更新或移除旧插件](#独立插件)，再重启 VS 和 DSH。VSIX 不会替你更新独立插件。新版会拒绝使用旧协议的审阅请求，包括早期预览版的请求。

1. **准备 DSH**　在本机安装并配置 DSH，例如运行 `npm install -g @deepseek-ai/dsh`。确保 VS 能找到 `dsh.cmd`。本次搭配测试的 DSH 版本是 `0.2.0-rc.2`。
2. **安装扩展**　从 [Marketplace](https://marketplace.visualstudio.com/items?itemName=VSworder.deepseek-harness-vs) 安装，或关闭 VS 后双击 [VSIX](https://github.com/VSworder/deepseek-harness-visual-studio/releases/download/v0.3.0/DeepSeekHarness.VisualStudio-0.3.0.vsix)。重启 VS，打开一个已保存的解决方案。
3. **打开会话**　选择 **Tools → DeepSeek Harness → Start session**。如果浏览器没有自动打开，访问终端显示的本地地址。会话期间保持终端运行，结束时在终端按 Ctrl+C。

**只用 Web 无需安装 `dsh-tui`。** 想在终端里对话时，再运行 `npm install -g @deepseek-harness-tui/dsh-tui`，选择 **Start TUI session**。

### 试着拒绝一次写入

在临时解决方案里选中几行代码，确认目录里没有 `review-demo.txt`，然后发给 DSH。

> 用 `mcp__vs__get_current_selection` 读取选区。只用 `write` 在解决方案目录新建 `review-demo.txt`，写入一行摘要。只尝试一次，不用 Shell。

VS 会在左侧显示磁盘原文，右侧显示建议内容。新文件的左侧为空。先在 **Reason** 里填入“先不创建文件”，再点 **Reject**。检查 DSH 是否收到这句话，并确认目录里依然没有这个文件。

点 **Accept** 后，DSH 还要执行其余权限和沙箱检查。实际写入由 DSH 工具完成。差异窗口以磁盘内容为准，可能与编辑器里未保存的内容不同。

## 从查引用到跑测试

### 只看一个重载的引用

假设 `Demo` 项目里有两个同名方法。要查 `Reader.Parse(int)`，可以把任务分成三步。

| 步骤 | DSH 调用 | 要看什么 |
| --- | --- | --- |
| 找声明 | `find_symbols` 传 `{"name":"Parse","project":"Demo"}` | 用 `signature` 选中整数重载 |
| 查引用 | `find_references` 传上一步的 `file`、`line` 和 `column` | 核对 `symbol`，查看排除声明本身的 `references` |
| 读调用点 | `navigate_to` 传某一条引用的位置 | VS 打开对应文件，把光标移到调用处 |

只传精确短名 `Parse`，省略 `project` 可跨项目找声明。位置参数示例为 `{"file":"Demo/Reader.cs","line":3,"column":17,"project":"Demo"}`。请使用查询实际返回的坐标。路径可相对解决方案，也可用绝对路径。行列从 1 开始，列按 UTF-16 代码单元计数。文件链接到多个项目时，`project` 用完整项目名选定起始文档，引用结果仍可跨项目。

**C# 和 Visual Basic** 默认查询当前 Roslyn 工作区，包含未保存的修改。C# 名称区分大小写，VB 忽略大小写。分部类可能有多个声明位置。

**Visual C++** 在装有 **使用 C++ 的桌面开发** 工作负载的 VS 2026 里加载 `.vcxproj`，等待索引就绪。给 `find_symbols` 传 `{"name":"Add","language":"cpp"}`。文件类查询和导航根据扩展名选择语言，请省略 `language`。索引可能滞后，引用结果只含 VS 确认的位置。从调用点反查最多核对 8 个候选，遇到歧义请从声明查起。[查看 C++ 限制](docs/protocol.md#source-queries-and-navigation)。

本次在 VS 2026 验证了 C++ 重载和跨文件引用。VS 2022 验证了缺少 C++ 组件时的提示，以及 C# 和 VB 查询仍能正常使用。

### 让 DSH 验证改动

先保存文件，再告诉 DSH 要运行什么。比如刚改了 `Parse`，可以这样问。

> 用 `build_solution` 构建当前解决方案，等任务结束。如果失败，结合构建输出和错误列表解释第一个错误。暂时不要修复，也不要改用 Shell。

核对 VS 提示中的解决方案和操作。**每次构建或测试都要单独选择 Allow once**，关闭窗口即拒绝。这条规则只覆盖下面的扩展工具。手动操作和 Shell 命令不会触发该窗口。项目代码可以在 DSH 沙箱外读写文件或联网，**只批准可信项目**。

| 操作 | 怎么运行 | 从哪里看结果 |
| --- | --- | --- |
| 构建 | `build_solution` 按 VS 当前配置构建 | 以 VS 构建事件为准。错误列表受筛选和刷新延迟影响 |
| .NET 测试 | `run_tests` 默认用 `dotnet test --no-restore`，先还原依赖 | 系统 .NET SDK 默认测试配置，需要可生成 TRX 的测试适配器。任务里有命令行输出和测试计数 |
| VS 原生测试 | `run_tests` 传 `{"runner":"test_explorer"}`，使用已安装的适配器运行全部测试 | 任务返回本轮计数，在 Test Explorer 查看具体失败项 |

启动会立即返回 `jobId`。每隔几秒用 `get_job` 查询，参数形如 `{"jobId":"…"}`。`awaiting_approval`、`running` 和 `cancelling` 都表示任务尚未结束。默认超时 600 秒，包含等待确认的时间。可传 `{"timeoutSeconds":600}`，范围 1 到 3600 秒。一个 VS 进程同时只运行一个扩展任务，内存保留最近 16 个任务。

**取消时请看运行方式。** 用同一编号调用 `cancel_job` 可撤回待确认的请求。取消或超时会停止独立的 `dotnet` 测试进程树。Test Explorer 收到运行命令后，取消或超时只会停止等待，实际停测请到 Test Explorer 操作。VS 构建也可能仍在运行。重试前检查 `result.mayStillBeRunning` 和 IDE 状态。[查看任务协议](docs/protocol.md#build-and-test-jobs)。

## MCP 工具

DSH 在工具名前加 `mcp__vs__`。下面 10 个只读工具不会额外请求审批。

| 只读工具 | 返回内容 |
| --- | --- |
| `mcp__vs__get_environment` | VS 进程、解决方案路径和工作区 |
| `mcp__vs__get_open_files` | 已打开的文档和当前活动文件 |
| `mcp__vs__get_current_selection` | 选区的路径、范围和文本。无选区时读取光标所在行，包含未保存的编辑 |
| `mcp__vs__get_solution_info` | 配置、平台、启动项目、已加载项目、目标框架和引用名 |
| `mcp__vs__get_document_symbols` | 文件中的类型、成员和签名 |
| `mcp__vs__find_symbols` | 与短名匹配的声明及位置 |
| `mcp__vs__find_references` | 指定位置的符号及其在解决方案中的引用 |
| `mcp__vs__get_errors` | VS 筛选后的错误列表。可传 `{"file":"App/Program.cs"}` 精确筛选 |
| `mcp__vs__get_output_window` | 构建或测试窗格末尾的文本。可传 `{"source":"test","maxChars":2000}` |
| `mcp__vs__get_job` | 任务进度、状态、结果和错误 |

| 操作工具 | 效果 | 额外确认 |
| --- | --- | --- |
| `mcp__vs__open_file` | 在编辑器中打开源码文件 | 显式连接 VS 时交给 DSH 询问 |
| `mcp__vs__navigate_to` | 打开文件并把光标移到指定行列 | 显式连接 VS 时交给 DSH 询问 |
| `mcp__vs__build_solution` | 请求构建已保存的解决方案 | VS 每次确认 |
| `mcp__vs__run_tests` | 请求运行 .NET 或 Test Explorer 测试 | VS 每次确认 |
| `mcp__vs__cancel_job` | 按编号请求取消 | 无需再次确认 |

文件结构、引用查询和导航仅支持已加载项目里的 C#、VB 和 C++ 源码文件。项目、诊断、文件结构和符号查询各有 200 条的上限，每个项目最多列出 100 个引用名。请检查 `warnings` 和 `truncated`。输出默认取 `build` 窗格末尾 8192 个 UTF-16 单元，最多 32768 个，可能跨多次运行。没有可读缓冲区时检查 `status` 和 `warning`。

> **0.3.0 客户端迁移**　`get_environment`、`get_open_files` 和 `get_current_selection` 的成功结果已改为 [JSON 字段](docs/protocol.md#editor-queries-in-030)。现在 15 个工具的解析顺序相同。先处理 JSON-RPC 错误，再检查 `result.isError`。为真时 `result.content[0].text` 是纯文本错误，成功时才按 JSON 解析。即使查询成功，返回的任务状态也可能是失败。

## 哪些改动会被审阅

- 插件在 DSH 的 `tools/pre-execute` 阶段处理 `write`、`edit` 和 `str_replace_editor` 的 `create`、`insert`、`str_replace`，按磁盘内容和参数重建提议。`view` 等读取操作不弹 diff。无法匹配或有歧义的替换由 DSH 自己拒绝。
- 通过 VS 菜单启动时，启动器明确指定当前桥的端口和令牌。桥失联、答复无效或无法显示 diff 时，插件会请求 DSH 原生审批。若桥确认会话不属于该工作区，则交回 DSH 常规权限流程。
- 仅在明确指定桥的会话中，插件会对疑似修改工作区的常见 Shell 命令请求 DSH 审批，例如 `Set-Content`、输出重定向、`sed -i`、`git checkout --`。对疑似新增的文件写入工具，每个会话按名称首次遇到时请求审批。两者都会在 DSH 里记录警告，不生成 VS diff。
- Shell 中的普通读取、构建、测试和 `bin`、`obj` 产物通常不会触发额外提示。判断依赖命令和路径的写法，可能误报，也可能漏掉脚本内部写入、动态路径或持久 Shell 切换目录后的操作。仍需保留 DSH 的权限控制。

## 从自己的终端启动

打开装有扩展的 VS 和解决方案，在解决方案目录运行以下 PowerShell 命令，启动 DSH Web 并挂载 VSIX 自带的插件。`--patch` 在启动时生效，插件更新后请重启 DSH。此命令不会修改 DSH profile。

```powershell
$patch = Join-Path $env:LOCALAPPDATA 'DeepSeekHarness\vs-bridge\dsh-patch.yml'
dsh.cmd --profile web --patch "$patch" --host 127.0.0.1 --port 0
```

### 独立插件

如果曾单独安装 `dsh-plugin-vs-gate`，先停止 DSH，再检查启动器使用的 profile。以下命令会调用 `pnpm`，以 `web` 为例，请按实际情况替换 profile 名称。

```powershell
dsh plugin --profile web list "@deepseek-harness-vs/dsh-plugin-vs-gate"
```

如果列表显示 `link:`，请查看链接目录内 `package.json` 的版本。如果是旧插件，请从对应的 profile 中移除它。不同 ID 下同时激活新旧插件时，整个会话的受审写入工具都会被拒绝，即使没有连接 VS。读取操作仍可用。

```powershell
dsh plugin --profile web remove "@deepseek-harness-vs/dsh-plugin-vs-gate"
```

改用 VSIX 自带的插件时，重启 VS 后，从 VS 菜单或用上面的 `--patch` 命令启动 DSH。

若继续使用独立插件，请在与 0.3.0 VSIX 配套的源码根目录中运行以下命令。它会修改指定的 profile，可能创建指向本地插件目录的链接。请保留该目录，并重启 VS 和 DSH。

```powershell
dsh plugin --profile web add ".\packages\dsh-plugin-vs-gate"
```

两种方式通常都通过锁文件发现 VS，可使用 diff 和 MCP 工具。没有显式桥接环境变量时，插件不启用额外的 Shell、新工具和导航提示。构建与测试工具仍须在 VS 内确认。找不到可用桥时，DSH 继续按原有权限规则处理。打开多个 VS 窗口时，建议从目标窗口的菜单启动，并用 `get_environment` 核对实例。

## 排查问题

| 现象 | 优先检查 |
| --- | --- |
| DSH 连到了另一个 VS 窗口 | 在目标窗口用菜单新开会话，用 `get_environment` 核对进程和解决方案 |
| 能查代码，修改时却没有差异窗口 | 在 **Status…** 检查桥、插件路径、启动器和工具调用次数。在 DSH 输出里查找 `entry did not activate` 或 `vs-gate:`，再做一次[拒绝写入测试](#试着拒绝一次写入) |
| 升级后写入被拒绝 | 核对其他 VS 实例版本，检查 DSH profile 是否还加载了[旧独立插件](#独立插件) |
| 错误列表为空，构建却失败 | 查看 `get_job` 返回的状态和构建输出。读取错误列表既不会启动构建，也无法证明构建成功 |

通过 **Open log** 查看 `%LOCALAPPDATA%\DeepSeekHarness\vs-extension.log`，其中记录启动信息、审阅决定、工具耗时和错误。[了解扩展能读取哪些数据](SECURITY.md)。

## 卸载

通过 **Extensions → Manage Extensions** 卸载 VSIX。若还想删除扩展生成的文件，可在卸载前停止相关会话，关闭其他 VS 实例，再使用 **Clean up installed files…**。确认后会删除共享目录 `%LOCALAPPDATA%\DeepSeekHarness\` 下的运行时文件。日志写入可能重新创建目录与日志文件。已启动的会话可能保留加载的插件。[独立插件](#独立插件)需另行在 DSH 中管理。

## 构建和测试

构建需要本机 VS 2022 17.14 的 **Visual Studio 扩展开发**和测试资源管理器组件、.NET Framework 4.8 目标包，以及任一本机 VS 的 C++ IDE 组件。`build.ps1` 用 `vswhere` 查找引用，允许使用 VS 2026 的 MSBuild 驱动构建。`-VsInstallRoot` 指向 17.14 安装根目录，`-CppInstallRoot` 可单独指定 C++ 元数据来源。Release 构建会在安装前检查 VSIX。

```powershell
.\tests\run-tests.ps1
.\build.ps1
```

VSIX 输出到 `artifacts\`。`.\build.ps1 -Install` 还会执行本机安装。插件测试使用隔离的本地桥，真实的 VS 交互和版本兼容性请按[手工检查清单](docs/testing.md)验证。

[更新记录](CHANGELOG.md) · [数据和权限边界](SECURITY.md) · [桥接协议](docs/protocol.md) · [MIT 许可](LICENSE.txt)
