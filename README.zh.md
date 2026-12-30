[English](README.md) | 中文

# DeepSeek Harness for Visual Studio

当 DeepSeek Harness（DSH）使用受支持的工具修改文件时，你可以在 Visual Studio 原生比较窗口里审阅改动。DSH 还能读取选区、解决方案、诊断和输出，查找 C#、Visual Basic 和 C++ 的声明与引用，并请求构建或运行测试。

这是面向 Windows 版 **Visual Studio** 的非官方社区扩展，与 DeepSeek 没有隶属关系。VS Code 有独立的扩展生态。

## 安装和启动

**0.3.0** 使用一个 x64 VSIX，要求 .NET Framework 4.8。下表列出安装目标，VS 2026 18.0–18.9 不在范围内。

| 目标宿主 | 会话窗口 |
| --- | --- |
| Visual Studio 2026 18.10 及更高的 18.x | VS 内置终端标签页 |
| Visual Studio 2022 17.14 | 独立控制台窗口 |

本轮使用 DSH 0.2.0-rc.2 [实测](docs/testing.md)了 VS 2022 17.14 和 VS 2026 18.13。就 C++ 而言，在装有 C++ 工作负载的 VS 2026 上验证了重载区分和跨文件引用。在 VS 2022 上验证了缺少该组件时的提示，以及 C# 和 Visual Basic 查询仍可正常使用。

> **升级提醒**　请先退出相关会话，一起更新装有该扩展的所有日用 VS 实例。它们共用插件文件，启动旧实例可能覆盖新版插件。升级 VSIX 不会更新 DSH profile 中的独立插件。0.3.0 的桥会拒绝沿用旧协议的审阅请求，包括早期预览版发出的请求。请在各个受影响的 profile 中[移除旧插件或安装配套版本](#独立插件)，重启 VS 和 DSH 后再审阅改动。一直使用 VSIX 自带插件的用户无需单独安装插件。

1. 安装并配置 DSH。可用 `npm install -g @deepseek-ai/dsh` 安装，确保 VS 可以找到 `dsh.cmd`。
2. 关闭 VS，双击发行附件 `DeepSeekHarness.VisualStudio-0.3.0.vsix` 安装。重新打开 VS 和一个已保存的解决方案。
3. 选择 **Tools → DeepSeek Harness → Start session**。DSH Web 默认在浏览器中打开。**保持终端运行**，结束时在终端按 Ctrl+C。若浏览器没有自动打开，使用终端显示的本地地址。

偏好终端界面时，可另装 `npm install -g @deepseek-harness-tui/dsh-tui`，选择 **Start TUI session**。Web 模式无需安装 TUI。

### 验证拒绝后文件不会落盘

在临时解决方案中选中一段代码，向 DSH 发出以下请求。

> 用 `mcp__vs__get_current_selection` 解释我选中的代码，再用 `write` 在解决方案目录新建 `review-demo.txt`，写一行摘要。只尝试一次，不用 Shell。

检查左侧的当前内容和右侧的提议。点 **Reject** 并附上理由，确认没有创建文件，DSH 也收到理由。点 **Accept** 只表示通过 VS 审阅，DSH 仍会执行其余权限和沙箱检查。实际写入由 DSH 工具完成。

如果没有弹出 diff，先在 **Status…** 核对桥接服务、插件路径、启动器和本次 VS 进程的工具调用次数。通过 **Open log** 查看 `%LOCALAPPDATA%\DeepSeekHarness\vs-extension.log` 中的启动信息、审阅决定、工具耗时和错误。检查 DSH 输出中是否出现 `entry did not activate` 或 `vs-gate:` 警告。能打开网页或调用 MCP 工具，仍需另行验证文件审阅。

## MCP 工具

| 工具 | 何时使用 |
| --- | --- |
| `mcp__vs__get_environment` | 核对连接的 VS 进程、解决方案路径和工作区 |
| `mcp__vs__get_open_files` | 查看编辑器中打开的文件及当前活动文件 |
| `mcp__vs__get_current_selection` | 读取选区、文件和行号，未选中时读取光标所在行。可包含未保存的修改 |
| `mcp__vs__get_solution_info` | 选择构建目标或调整依赖前，查看当前配置、平台、启动项目及已加载项目的目标框架和引用名称 |
| `mcp__vs__get_errors` | 读取 VS 当前筛选后的错误列表。可用 `{"file":"App/Program.cs"}` 按解决方案相对路径或绝对路径精确筛选 |
| `mcp__vs__find_symbols` | 按精确短名查找类型和成员声明，通过签名区分重载 |
| `mcp__vs__find_references` | 从源码中的具体位置确定符号，在整个解决方案中查找其引用 |
| `mcp__vs__get_document_symbols` | 列出托管文档或 C++ 索引中的类型、成员和签名，最多 200 条 |
| `mcp__vs__get_output_window` | 读取 VS 构建或 Test Explorer 输出的末尾，如 `{"source":"test","maxChars":2000}`。默认读取 `build` 的 8192 个 UTF-16 单元，上限 32768 |
| `mcp__vs__get_job` | 用 `jobId` 查询任务进度、结果、错误及警告，无需再次审批 |
| `mcp__vs__open_file` | 在 VS 中打开指定的 C#、VB 或 C++ 源码文档，改变编辑器焦点 |
| `mcp__vs__navigate_to` | 打开文档并把光标定位到指定行列 |
| `mcp__vs__build_solution` | 经 VS 单次确认，按当前配置构建已保存的解决方案，返回任务编号 |
| `mcp__vs__run_tests` | 经 VS 单次确认，默认运行 `dotnet test --no-restore`，也可请求 Test Explorer 运行全部测试 |
| `mcp__vs__cancel_job` | 用任务编号请求取消，包括仍待确认的任务，不再弹窗 |

**0.3.0 有不兼容变更**。15 个工具成功时都在 MCP 文本中返回 JSON。客户端应先处理 JSON-RPC 错误，再检查 `result.isError`。若为真，`result.content[0].text` 是纯文本错误消息。成功时再将它解析为 JSON。解析前三个工具的客户端请改读[编辑器报告字段](docs/protocol.md#editor-queries-in-030)。

如果返回了 `warnings` 和 `truncated`，请检查这两个字段。最多列出 200 个项目，每个项目最多列出 100 个引用名称。部分项目系统无法提供所有字段。诊断最多返回 200 条，行列从 1 开始，缺失字段为 `null`。读取错误列表不会启动构建，空列表也不能证明构建通过。

文件结构和打开文件需要 `file`，导航还需要从 1 开始的 `line` 和 UTF-16 `column`。只接受当前解决方案已加载的 C#、VB 或 C++ 项目源码文档，链接文件有歧义时补充 `project`。显式连接 VS 时，插件会把改变编辑器焦点的两项操作交给 DSH 询问。只读查询不增加审批。

### 请求构建或运行测试

先自行保存改动。每次通过 `build_solution` 或 `run_tests` 启动任务，都要在 VS 单独核对目标和操作。点 **Allow once** 才会执行，关闭窗口视作拒绝。此确认不适用于 Shell 命令或手动运行。项目代码可以读写文件、访问网络，且不经过文件 diff，请只运行可信项目。

`run_tests` 默认运行 `dotnet test --no-restore`。请先还原项目依赖。此方式使用系统 .NET SDK 的默认测试配置，需要支持 TRX 的测试适配器。

要用 VS 原生的“运行所有测试”，传 `{"runner":"test_explorer"}`。VS 需要对应的测试适配器。任务返回本轮计数，具体失败详情请在 Test Explorer 中查看。取消或超时会结束等待，原生运行可能继续，需要停止时请在 Test Explorer 中操作。

启动时传 `{}` 或 `{"timeoutSeconds":600}`，范围 1 到 3600 秒，包含等待审批的时间。用返回的 `{"jobId":"…"}` 每隔几秒调用 `get_job`。处于 `awaiting_approval`、`running` 或 `cancelling` 时继续等待。每个实例一次只能运行一个任务，内存保留最近 16 个。取消可能需要等待 VS 完成，若 `mayStillBeRunning` 为真，请到 VS 核实。

原生构建以 VS 构建事件为准。错误列表受筛选和刷新延迟影响。输出窗格可能包含多次运行，尚无可读缓冲区时检查 `status` 和 `warning`。命令行测试的输出在任务结果里，和 Test Explorer 窗格分开。[任务协议](docs/protocol.md#build-and-test-jobs)列出了各状态和限制。

### 查找某个重载的调用位置

默认搜索 VS 当前工作区中的 C# 和 Visual Basic 代码快照，包括未保存的编辑。以查找 `Demo` 项目里 `Reader.Parse(int)` 的调用位置为例。

1. 用 `{"name":"Parse","project":"Demo"}` 调用 `mcp__vs__find_symbols`。只传短名，不带限定名、括号或通配符。C# 区分大小写，Visual Basic 忽略大小写。`project` 须与项目名完全一致，省略时会搜索所有支持的项目。
2. 在 `symbols` 中按 `signature` 找到接收整数的重载，把它的位置传给 `mcp__vs__find_references`。例如 `{"file":"Demo/Reader.cs","line":3,"column":17,"project":"Demo"}`。路径可用绝对路径或相对解决方案的路径。行列从 1 开始，列按 UTF-16 代码单元计数。同一个文件链接到多个项目时，用精确项目名 `project` 选定起始文档，结果仍可包含其他项目里的引用。

引用报告用 `symbol` 标明解析到的符号，并在 `references` 中列出引用，排除声明本身。`symbols` 和 `references` 的每条记录均包含 `project`、`language`、`file`、`line`、`column`、`kind` 和 `signature`。分部类可以有多个声明位置。每次搜索最多返回 200 条，评估改动影响前请检查 `truncated` 和 `warnings`。

### 查找 Visual C++ 符号

在装有 **使用 C++ 的桌面开发** 工作负载的 VS 2026 中加载 `.vcxproj`，等待索引就绪。给 `find_symbols` 传 `{"name":"Add","language":"cpp"}`，根据签名选择重载，再把它的 `file`、`line` 和 `column` 传给 `find_references` 或 `navigate_to`。带文件参数的工具根据扩展名识别 C++。索引可能滞后于编辑，引用只返回 VS 确认的位置。调用点有歧义或同名候选超过 8 个时，请从声明位置查询。索引不完整或标识符不受支持时，工具会报告错误。具体限制见[协议](docs/protocol.md)。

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

如果曾单独安装插件，先停止 DSH，再检查启动器使用的 profile。以下命令会调用 `pnpm`，以 `web` 为例，请按实际情况替换 profile 名称。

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
