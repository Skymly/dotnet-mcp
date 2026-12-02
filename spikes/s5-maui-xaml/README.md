# Spike S5: MAUI XamlC / CompiledBindings 技术路线

Issue [#96](https://github.com/Skymly/dotnet-mcp/issues/96)（阻断 Spec [#84](https://github.com/Skymly/dotnet-mcp/issues/84) P2）。验证 MAUI `.xaml` 能否挂在现有 `xaml_*` 工具面上，以及 XamlC / SourceGen 与 Avalonia NameGenerator 的归因差异。

本 spike **不**改产品 MCP 工具面。

2026-12-01 注：现有 fixture 使用标准 2009 XAML 指令命名空间，并启用严格 XAML 编译和 XC0022 错误。CONCLUSIONS 中原有测量是旧 2006 fixture 的历史结果，不代表新版 fixture 的新测量。

## 如何跑

```powershell
cd spikes/s5-maui-xaml
dotnet build fixtures/MauiPage/MauiPage.csproj
dotnet test src/S5.Verification/S5.Verification.csproj
dotnet test ../../tests/DotNetMcp.MauiWorkloadTests -c Release
```

需要本机 MAUI workload（已测：`maui-windows` 10.0.20）。

## 布局

| 路径 | 作用 |
|------|------|
| `fixtures/MauiPage` | `UseMaui` + `MainPage.xaml`（x:Class / x:Name / x:DataType Binding） |
| `src/S5.Verification` | MSBuildWorkspace 观测 SourceGen 树与字段 |

结论见 [CONCLUSIONS.md](CONCLUSIONS.md)。
