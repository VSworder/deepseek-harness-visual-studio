[English](README.md) | 中文

# DeepSeek Harness for Visual Studio

在 Visual Studio 的原生比较窗口里审阅 DeepSeek Harness（DSH）提议的文件改动。DSH 还能读取当前选区、解决方案配置和错误列表，并通过 Roslyn 查找 C# 和 Visual Basic 代码中的声明和引用。

这是面向 Windows 版 **Visual Studio** 的非官方社区扩展，与 DeepSeek 没有隶属关系。VS Code 有独立的扩展生态。

## 安装和启动

**0.2.4 本地预览版**使用一个 x64 VSIX，要求 .NET Framework 4.8。下表列出安装目标，VS 2026 18.0–18.9 不在范围内。

| 目标宿主 | 会话窗口 |
| --- | --- |
| Visual Studio 2026 18.10 及更高的 18.x | VS 内置终端标签页 |
| Visual Studio 2022 17.14 | 独立控制台窗口 |

同一份 0.2.4 包已在 VS 2022 17.14 和 VS 2026 18.13 的隔离实例中通过声明与引用查找测试。[测试说明](docs/testing.md)包含生成 C# 和 Visual Basic 混合解决方案的复测步骤。

1. 安装并配置 DSH。可用 `npm install -g @deepseek-ai/dsh` 安装，确保 VS 可以找到 `dsh.cmd`。
2. 关闭 VS，双击对应版本的 `DeepSeekHarness.VisualStudio.vsix` 安装。重新打开 VS 和一个已保存的解决方案。
3. 选择 **Tools → DeepSeek Harness → Start session**。DSH Web 默认在浏览器中打开。**保持终端运行**，结束时在终端按 Ctrl+C。若浏览器没有自动打开，使用终端显示的本地地址。

偏好终端界面时，可另装 `npm install -g @deepseek-harness-tui/dsh-tui`，选择 **Start TUI session**。Web 模式无需安装 TUI。

### 验证拒绝后文件不会落盘

在临时解决方案中选中一段代码，向 DSH 发出以下请求。

> 用 `mcp__vs__get_current_selection` 解释我选中的代码，再用 `write` 在解决方案目录新建 `review-demo.txt`，写一行摘要。只尝试一次，不用 Shell。

检查左侧的当前内容和右侧的提议。点 **Reject** 并附上理由，确认没有创建文件，DSH 也收到理由。点 **Accept** 只表示通过 VS 审阅，DSH 仍会执行其余权限和沙箱检查。实际写入由 DSH 工具完成。

如果没有弹出 diff，先在 **Status…** 核对桥接服务、插件路径、启动器和本次 VS 进程的工具调用次数。通过 **Open log** 查看 `%LOCALAPPDATA%\DeepSeekHarness\vs-extension.log` 中的启动信息、审阅决定、工具耗时和错误。检查 DSH 输出中是否出现 `entry did not activate` 或 `vs-gate:` 警告。能打开网页或调用 MCP 工具，仍需另行验证文件审阅。

## 七个只读 MCP 工具

| 工具 | 何时使用 |
| --- | --- |
| `mcp__vs__get_environment` | 核对连接的 VS 进程、解决方案路径和工作区 |
| `mcp__vs__get_open_files` | 查看编辑器中打开的文件及当前活动文件 |
| `mcp__vs__get_current_selection` | 读取选区、文件和行号，未选中时读取光标所在行。可包含未保存的修改 |
| `mcp__vs__get_solution_info` | 选择构建目标或调整依赖前，查看当前配置、平台、启动项目及已加载项目的目标框架和引用名称 |
| `mcp__vs__get_errors` | 读取 VS 当前筛选后的错误列表。可用 `{"file":"App/Program.cs"}` 按解决方案相对路径或绝对路径精确筛选 |
| `mcp__vs__find_symbols` | 按精确短名查找类型和成员声明，通过签名区分重载 |
| `mcp__vs__find_references` | 从源码中的具体位置确定符号，在整个解决方案中查找其引用 |

后四个工具需要已保存的解决方案，通过 MCP 文本返回 JSON。请检查 `warnings` 和 `truncated`。最多列出 200 个项目，每个项目最多列出 100 个引用名称。部分项目系统无法提供所有字段。诊断最多返回 200 条，行列从 1 开始，缺失字段为 `null`。读取错误列表不会启动构建，空列表也不能证明构建通过。

### 查找某个重载的调用位置

两个搜索工具都使用 VS 当前工作区中的 C# 和 Visual Basic 代码快照，包括未保存的编辑。以查找 `Demo` 项目里 `Reader.Parse(int)` 的调用位置为例。

1. 用 `{"name":"Parse","project":"Demo"}` 调用 `mcp__vs__find_symbols`。只传短名，不带限定名、括号或通配符。C# 区分大小写，Visual Basic 忽略大小写。`project` 须与项目名完全一致，省略时会搜索所有支持的项目。
2. 在 `symbols` 中按 `signature` 找到接收整数的重载，把它的位置传给 `mcp__vs__find_references`。例如 `{"file":"Demo/Reader.cs","line":3,"column":17,"project":"Demo"}`。路径可用绝对路径或相对解决方案的路径。行列从 1 开始，列按 UTF-16 代码单元计数。同一个文件链接到多个项目时，用精确项目名 `project` 选定起始文档，结果仍可包含其他项目里的引用。

引用报告用 `symbol` 标明解析到的符号，并在 `references` 中列出引用，排除声明本身。`symbols` 和 `references` 的每条记录均包含 `project`、`language`、`file`、`line`、`column`、`kind` 和 `signature`。分部类可以有多个声明位置。每次搜索最多返回 200 条，评估改动影响前请检查 `truncated` 和 `warnings`。

## 哪些改动会被审阅

- 插件在 DSH 的 `tools/pre-execute` 阶段处理 `write`、`edit` 和 `str_replace_editor` 的 `create`、`insert`、`str_replace`，按磁盘内容和参数重建提议。`view` 等读取操作不弹 diff。无法匹配或有歧义的替换由 DSH 自己拒绝。
- 通过 VS 菜单启动时，启动器明确指定当前桥的端口和令牌。桥失联、答复无效或无法显示 diff 时，插件会请求 DSH 原生审批。若桥确认会话不属于该工作区，则交回 DSH 常规权限流程。
- 仅在明确指定桥的会话中，插件会对疑似修改工作区的常见 Shell 命令请求 DSH 审批，例如 `Set-Content`、输出重定向、`sed -i`、`git checkout --`。对疑似新增的文件写入工具，每个会话按名称首次遇到时请求审批。两者都会在 DSH 里记录警告，不生成 VS diff。
- 普通读取、构建、测试和 `bin`、`obj` 产物通常不会触发额外提示。判断依赖命令和路径的写法，可能误报，也可能漏掉脚本内部写入、动态路径或持久 Shell 切换目录后的操作。仍需保留 DSH 的权限控制。

## 从自己的终端启动

打开装有扩展的 VS 和解决方案，在解决方案目录运行以下 PowerShell 命令，临时挂载 VSIX 自带的插件。扩展不会修改 DSH profile。

```powershell
$patch = Join-Path $env:LOCALAPPDATA 'DeepSeekHarness\vs-bridge\dsh-patch.yml'
dsh.cmd --profile web --patch "$patch" --host 127.0.0.1 --port 0
```

希望自己的启动脚本长期使用插件时，也可选择由 DSH 将插件装进当前 profile。此命令会修改该 profile，安装的是 GitHub 仓库中的版本。测试本地候选版时请用上面的 `--patch` 命令，以免插件版本不一致。

```powershell
dsh plugin add "github:VSworder/deepseek-harness-visual-studio#packages/dsh-plugin-vs-gate"
```

两种方式通常都通过锁文件发现 VS，可使用 diff 和只读工具。没有显式桥接环境变量时，插件不启用额外的 Shell 和新工具提示。找不到可用桥时，DSH 继续按原有权限规则处理。打开多个 VS 窗口时，建议从目标窗口的菜单启动，并用 `get_environment` 核对实例。

## 卸载

通过 **Extensions → Manage Extensions** 卸载 VSIX。若还想删除扩展生成的文件，可在卸载前停止相关会话，关闭其他 VS 实例，再使用 **Clean up installed files…**。确认后会删除共享的 `%LOCALAPPDATA%\DeepSeekHarness\` 目录。通过 `dsh plugin add` 安装的插件需另行在 DSH 中管理。

## 构建和测试

构建需要本机 VS 2022 17.14 的 **Visual Studio 扩展开发**组件和 .NET Framework 4.8 目标包。`build.ps1` 用 `vswhere` 查找 17.14 的引用程序集，允许使用 VS 2026 的 MSBuild 驱动构建。`-VsInstallRoot` 指向 17.14 安装根目录。

```powershell
node tests/plugin-rebuild.test.mjs
.\build.ps1
```

VSIX 输出到 `artifacts\`。`.\build.ps1 -Install` 还会执行本机安装。插件测试使用隔离的本地桥，真实的 VS 交互和版本兼容性请按[手工检查清单](docs/testing.md)验证。

[更新记录](CHANGELOG.md) · [数据和权限边界](SECURITY.md) · [桥接协议](docs/protocol.md) · [MIT 许可](LICENSE.txt)
