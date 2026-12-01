# Spike S3: MCP 长耗时操作与客户端超时实测

Issue [#4](https://github.com/Skymly/dotnet-mcp/issues/4)。验证 ADR-0003：在真实 MCP 超时约束下，加载交互应采用何种形状。

## 依赖

- 根 `global.json` 要求 .NET SDK 10.0.100，允许 `latestFeature` 的 10.0.x；在本目录用 `dotnet --version` 检查（本次 Windows：10.0.303）。S3 的目标是 `net8.0`，启动时需要 .NET 8 运行时。这与选择哪个 SDK 构建是两回事。
- NuGet：`ModelContextProtocol` **2.1.0**、`ModelContextProtocol.Extensions.Tasks` **2.1.0**

## 如何跑

```powershell
cd spikes/s3-mcp-long-running

# 协议接缝测试（常跑）
dotnet test src/S3.Tests/S3.Tests.csproj

# In-process 场景（manual / tasks / timeout / progress / concurrent / cancel / soft-budget / all）
dotnet run --project src/S3.Harness -- all

# 真实 stdio 子进程（最接近 Cursor / Claude Code 的传输）
$dll = "src/S3.Server/bin/Debug/net8.0/S3.Server.dll"
dotnet build src/S3.Server
dotnet run --project src/S3.Harness -- stdio list $dll
dotnet build src/S3.Harness
$probe = "src/S3.Harness/bin/Debug/net8.0/S3.Harness.dll"
dotnet $probe stdio timeout-60 $dll > timeout-new.json            # 调用方显式设置 60s
dotnet $probe stdio progress-60 $dll > progress-new.json          # 相同期限，接收进度
dotnet $probe stdio no-caller-deadline $dll > no-deadline-new.json # 不传调用方取消令牌
Get-Content no-deadline-new.json -Raw | ConvertFrom-Json
dotnet run --project src/S3.Harness -- stdio manual $dll
dotnet run --project src/S3.Harness -- stdio tasks $dll
```

## Claude Code CLI

配置样例：[`clients/claude-code.mcp.json`](clients/claude-code.mcp.json)。

```powershell
# 在已登录的客户端，从 spike 目录启动上面已构建的服务。
# 不设置 MCP_TIMEOUT（启动/连接阶段），也不覆盖工具调用期限。记录 CLI 版本。
claude --version
$probePrompt = "Call sleep_long once with seconds=90. Report its result or the exact tool error. Then call dump_observations and report the sleep_long enter and completed or cancelled timestamps; do not retry."
$clock = [Diagnostics.Stopwatch]::StartNew()
claude -p --strict-mcp-config --mcp-config clients/claude-code.mcp.json `
  $probePrompt
$clock.Elapsed   # 整个客户端进程；工具耗时以服务的 enter 和终态时间为准
```

先区分未登录、服务初始化失败、工具未获批准和 `tools/call` 开始后的错误。没有 `enter` 就没有测到长工具调用；只有 `enter` 没有终态时报告为未观察到结束。第二次仅在客户端版本支持独立工具调用期限时，显式设为 120 秒，用同一条命令重跑，记录具体设置。不把 `MCP_TIMEOUT` 当成此对照。`slow_open(5)` 加状态轮询是手工加载实验，不是 `sleep_long(90)` 的超时实验。

## 布局

| 路径 | 作用 |
|------|------|
| `src/S3.Core` | `SlowJobStore` / soft-budget / 观测日志 |
| `src/S3.Server` | stdio MCP 服务器 + `.WithTasks` |
| `src/S3.Harness` | in-process 场景 + stdio 探针 |
| `src/S3.Tests` | 协议接缝测试 |
| `clients/` | Claude Code / 通用 stdio 配置样例 |
| `data/` | 探针原始 JSON/文本结果 |

结论文档见 [CONCLUSIONS.md](CONCLUSIONS.md)。
