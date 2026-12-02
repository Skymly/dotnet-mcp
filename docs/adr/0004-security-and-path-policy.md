# ADR-0004: 安全与路径策略

## 状态

Accepted（2026-08-02），**Amended（2026-08-19 Amendment 1；2026-08-20 Amendment 2 Diagnostic fix；2026-08-20 Amendment 3 Code Refactoring；2026-09-02 Amendment 4 fail-closed roots；2026-09-12 Amendment 5 `.sln`/`.slnx` post-load graph gate；2026-09-15 Amendment 6 analyzer 引用纳入图门禁；2026-10-09 Amendment 7 现行写面；2026-10-11 Amendment 8 受信根并集；2026-10-25 Amendment 9 Rename preview 写集合含已注册 XAML 文档；2026-10-26 Amendment 10 加载图文档集合允许工具链根只读文件；2026-10-26 Amendment 11 analyzer 引用改为非锁定字节加载并可随 Epoch 刷新）**

## 上下文

ADR-0001/0002 原稿完全未提及安全，而本项目是**面向公开发布的产品**（Issue #1），其读侧能力本质上是「按路径读取源码与元数据并返回给模型」。威胁面：

- MCP 服务器以用户身份运行，能读用户账户可读的一切文件。若 `workspace_open` 接受任意路径，一个被提示注入的模型可以让服务器打开 `~/.ssh`、凭据目录、其他仓库并把内容回传。
- 加载解决方案会**执行代码**：MSBuild 求值会运行 SDK/自定义 target，Roslyn 运行 analyzer/源生成器——都是第三方代码。打开不受信任的仓库等于执行其构建逻辑。
- 生成文档、诊断消息、XML 文档注释都会进入返回内容，可能夹带针对上游模型的提示注入文本。

先行实践：darylmcd-Roslyn-Backed-MCP 有 sanctioned-root 限制（拒绝会话仓库外的路径），Argha713-dotnet-mcp-server 有路径白名单 + SQL 只读 + HTTP 白名单 + 审计日志。

## 决策

### 1. 受信根（sanctioned roots）

服务器启动时确定一组受信根（启动参数 `--roots` 或环境变量 `DOTNET_MCP_TRUSTED_ROOTS`）。二者皆空则启动失败，不再默认使用进程工作目录。所有路径参数必须解析后落在某个受信根之内，否则拒绝并返回可操作错误。

- 路径先规范化（完整路径、解析 `..`、解析符号链接/junction）再比对前缀，避免遍历绕过。
- 拒绝时**不回显目标路径内容**，仅说明策略。

### 2. 明确的"打开即执行"告知

文档与 `workspace_open` 的工具描述必须写明：加载解决方案会运行 MSBuild 求值与该项目引用的 analyzer/源生成器，等同于在该仓库执行构建逻辑；不要对不受信任的代码库使用。这是一个**不可通过技术手段消除**的性质（Roslyn 语义分析必须加载这些程序集），只能显式告知。

### 3. 默认只读 + 显式 opt-in 的受限 Workspace Edit

默认工具面仍是读：导航、分析、诊断、归因。**不**提供通用写文件、补丁、命令或网络工具。

2.0 起允许一类显式 opt-in 写：`symbol_preview_rename`（及后续 `symbol_apply_rename`）构成 Workspace Edit 合同。Preview 不写盘；Apply 只写 preview 已声明且落在受信根内的已有解决方案文档，并必须套 `WriteSuppression`（Spike S4）。

工具表面清单快照测试继续挡住 `apply_edit` / `patch_file` / `write` / `shell` / 网络碎片；允许名单只增加 rename 两步（本票只加 preview）。

### 4. 输出侧的注入意识

返回内容（源码片段、诊断消息、生成代码、XML 注释）视为**不可信数据**，不得由服务器自行解释为指令；结构化输出中对其明确标注来源（文件路径/生成器身份，见 ADR-0001 归因），使上游模型与用户能判断出处。

### 5. 不记录敏感内容

日志记录操作与路径元数据，**不记录源码正文**；日志默认落在用户本地、可关闭；不发送任何遥测到外部。

### 6. 拒绝而非静默降级

策略拒绝、工作区未就绪、符号不存在三类情况必须可区分且各有 `SuggestedAction`——静默返回空结果会让模型编造解释。

## 后果

- `workspace_open` 增加受信根校验，多仓库场景需用户显式配置额外根。
- 需要一份面向用户的安全说明（README 的安全小节）：受信根、打开即执行、只读、日志。
- 工具表面清单需有快照测试以守护"只读"承诺。
- 路径规范化需覆盖 Windows 特有情形（大小写不敏感、UNC、junction、`\\?\` 前缀）——列入实现清单。

## 相关决策

- ADR-0002：加载入口与格式支持
- ADR-0003：`workspace_open` / `workspace_status` 形状


## Amendment 1（2026-08-19）：受限 Workspace Edit

证据：[`spikes/s4-rename/CONCLUSIONS.md`](../../spikes/s4-rename/CONCLUSIONS.md)、Spec #84、#86。

§3 从「纯只读」改为「默认只读 + 显式 rename preview/apply」。受信根、打开即执行、审计不记源码正文不变。

## Amendment 2（2026-08-20）：Diagnostic fix

证据：`spikes/s6-codefix/CONCLUSIONS.md`、Spec #104。

§3 允许名单从 rename 两步扩为 rename 两步 + `diagnostics_list_fixes` / `diagnostics_preview_fix` / `diagnostics_apply_fix`。仍禁止通用写 / 补丁 / shell / 网络。受信根、打开即执行、审计不记源码正文不变。

## Amendment 3（2026-08-20）：Code Refactoring

证据：`spikes/s8-refactoring/CONCLUSIONS.md`、Spec #116。

§3 允许名单从 rename 两步 + Diagnostic fix 三步扩为再加 `symbol_list_refactorings` / `symbol_preview_refactoring` / `symbol_apply_refactoring`。仍禁止通用写 / 补丁 / shell / 网络。受信根、打开即执行、审计不记源码正文不变。

## Amendment 4（2026-09-02）：fail-closed 路径门禁

证据：安全审计 High 项、`TrustedGraphGate`、`SecurityHighFixTests`。

1. **显式受信根**：`TrustedRoots.FromStartup` 在 `--roots` 与 `DOTNET_MCP_TRUSTED_ROOTS` 皆空时抛错，不回落到进程 CWD。
2. **规范化 fail-closed**：逐段 canonicalize（含父目录 reparse point）。无法解析或悬空的 symlink/junction 抛 `PathPolicyException`，`Contains` 视为不在根内。Unix 根 `"/"` 不得被 trim 成空串。
3. **图门禁**：`.slnf` 项目条目在 MSBuild 打开前检查；加载后对磁盘上的 project/document 路径再检查，拒绝则释放已加载 solution。
4. **apply 前最后一次根校验**：`WriteDeclaredPaths` 在 `File.WriteAllText` 之前重新规范化并 `ContainsNormalized` 闸门最终路径。
5. **F# 快照**：随 Epoch 冻结；磁盘枚举跳过 symlink 目录并套 TrustedRoots。

## Amendment 5（2026-09-12）：`.sln` / `.slnx` / 单项目图门禁时机

证据：复查 #228 / #241。

- **`.slnf`**：`TrustedGraphGate.EnsureProjectPathsUnderRoots` 在 MSBuild 打开任何项目**之前**跑（pre-open）。
- **`.sln` / `.slnx` / 单项目**：入口路径仍先过 `workspace_open` 的 trusted root。图上的 `ProjectReference` 是 **post-load**：`OpenSolutionAsync` / `OpenProjectAsync` 完成 MSBuild 求值之后才 `EnsureLoadedSolutionUnderRoots`。根外项目引用会在被拒绝之前被求值。这是明确残余，不是漏检。
- 入口路径本身必须先过 trusted root（现有 `workspace_open` 检查保留）。

## Amendment 6（2026-09-15）：AnalyzerReferences 纳入图门禁

证据：#254。图门禁覆盖的是**会被执行**的面：project、document、analyzer。仍是 Amendment 5 的 **post-load**（不改为 pre-open）。

- **查什么**：加载后遍历每个 `project.AnalyzerReferences`，只读 `AnalyzerReference.FullPath`。空路径或磁盘上不存在的引用跳过（in-memory / 未物化）。非空且存在的路径必须落在受信根 **或** 工具链根内，否则抛 `LoadedGraphOutsideTrustedRootsException`；拒绝文案说明是 analyzer 引用越界，**不回显路径**（ADR-0004 §1）。
- **不调用** `GetAnalyzers()` / `GetGenerators()` / `GetAnalyzersForAllLanguages()`：那些会把 DLL 加载进进程，等于在门禁之前执行了它。
- **工具链根**（`ToolchainRoots`，与 `TrustedRoots` 分开）：受信根是用户声明的；工具链根是运行环境推出来的。并集为：
  - **dotnet 根**：`MsBuildBootstrap.TryFindNewestSdkDirectory` 选中的 `sdk/<ver>` 上溯一级；再从 `RuntimeEnvironment.GetRuntimeDirectory()` 往上找到同时含 `sdk` 与 `shared` 的那一级（Linux CI 上前者可能为 null）。
  - **NuGet 包目录**：`NUGET_PACKAGES`，否则 `<UserProfile>/.nuget/packages`；再加 `NUGET_FALLBACK_PACKAGES` 与 `<dotnet>/sdk/NuGetFallbackFolder`（存在才加）。
- **MetadataReferences 有意不查**：Roslyn 读它们只解析 PE 元数据，不执行代码。纳入会把 `packs/` 和 NuGet 全部拦下，换不来安全收益。

## Amendment 7（2026-10-09）：状态行补列 Amendment 2/3，现行写面

证据：2026-09-22 全仓审核发现 ARCH1-2。状态行此前漏列已存在的 Amendment 2 与 Amendment 3。§3 原文「允许名单只增加 rename 两步（本票只加 preview）」是 2026-08-02 当时的注记，本 Amendment 不改该句。

现行 Workspace Edit 允许名单以 Amendment 1–3 为准，共 8 个工具：

- rename：`symbol_preview_rename`、`symbol_apply_rename`
- Diagnostic fix：`diagnostics_list_fixes`、`diagnostics_preview_fix`、`diagnostics_apply_fix`
- Code Refactoring：`symbol_list_refactorings`、`symbol_preview_refactoring`、`symbol_apply_refactoring`

另有 `workspace_check_drift` 会修复源文件漂移并推进 epoch。它不是 Workspace Edit 的 preview/apply，但是第九个会改工作区或落盘的工具。仍禁止通用写 / 补丁 / shell / 网络。只读状态行和 §3、不读 Amendment 1–3 与本 Amendment，会漏掉真实落盘入口。

## Amendment 8（2026-10-11）：`--roots` 与 `DOTNET_MCP_TRUSTED_ROOTS` 取并集

证据：2026-09-22 全仓审核发现 SEC1-4。§1 原文「启动参数 `--roots` 或环境变量 `DOTNET_MCP_TRUSTED_ROOTS`」的「或」没有说明两者同时存在时的合并语义。本 Amendment 不改该句。

`TrustedRoots.FromStartup` 在两者都非空时取并集：命令行根与环境变量根都进入受信集合，规范化后去重。任一侧为空则只用另一侧。两侧都空仍 fail-closed，不回落进程工作目录。

## Amendment 9（2026-10-25）：Rename preview 写集合纳入已注册 XAML 文档

证据：#525、ADR-0005 Amendment 1、ADR-0006。

§3/Amendment 7 的「已存在解决方案文档」写集合扩为「解决方案手写文档 + Rename preview 切片覆盖的、受信根内已注册 XAML 文档（`AdditionalDocuments`）」。允许名单不变——仍是 Amendment 7 列出的 8 个 Workspace Edit 工具加 `workspace_check_drift`；不新增写工具。XAML 切片走同一 apply 管线：写前根校验、`PreviewTargetMissing`、编码/BOM 保持、`SourceEncodingRefused`、`WriteSuppression` 与 Epoch 推进规则原样适用；不增删文件（类型改名不改文件名）。

## Amendment 10（2026-10-26）：加载图文档集合允许工具链根只读文件

证据：#544 —— xunit v3（以及任何以 contentFiles/`_content` 方式往编译里注入 `.cs` 的包）把 NuGet 全局包缓存下的源文件编进 `project.Documents`；只配仓库根为受信根时 `workspace_open` 被 post-load 图门禁拒绝，真实仓库打不开。

- **document / AdditionalDocument 的接受集合**从「仅受信根」扩为「受信根 ∪ 工具链根」（`ToolchainRoots`，Amendment 6 的同一集合：NuGet 包缓存、`NUGET_FALLBACK_PACKAGES`、dotnet 安装根）。理由与 analyzer 相同：MSBuild 求值与 analyzer 每次构建已经从这些根执行代码，允许「读」严格弱于既有的「执行」；这些是工具链注入的只读内容，不是用户声明的输入。
- **project 路径与 `.slnf` 条目不变**，仍仅受信根——包缓存内的项目不是合法场景。
- **写集合不变**：`Preview` / `Apply` / `WriteDeclaredPaths` 的各道根校验仍只接受受信根（`PreviewPathOutsideTrustedRoots` / `PathOutsideTrustedRoots`）——工具链根文档可读、不可写。
- **漂移路径**：`workspace_check_drift` 的 `DetectDrift` 用同一「受信 ∪ 工具链」读集合做磁盘比对，工具链根文档内容一致时不再报 `OutsideTrustedRoots` 假旗，分歧时如实标记 `ContentMismatch` / `MissingOnDisk`；但修复文本读取仍只走受信根，所以这类标记永远 `Repaired:false`——刷新手段是重新 `workspace_open`。
- 拒绝文案区分两类根：document 的拒绝消息与 analyzer 一致写「trusted roots and toolchain roots」，不回显路径内容（§1）。

## Amendment 11（2026-10-26）：analyzer 引用改为非锁定字节加载并随 Epoch 刷新

证据：#549 —— `MSBuildWorkspace` 交付的 `AnalyzerFileReference` 是惰性、路径绑定的；默认 loader 在首次 `GetGenerators`/`GetAnalyzers` 时把 DLL 内存映射进进程，Windows 下文件被锁到会话结束，工作区内重建的生成器既写不进输出目录也不会被后续诊断拾取（陈旧生成器伪影变成假诊断）。

- **图门禁时机不变**：`EnsureLoadedSolutionUnderRoots` 仍先跑（Amendment 6），用原始 `FullPath` 判定；通过后 host 才把每个 on-disk `AnalyzerFileReference` 换成同路径、由 `NonLockingAnalyzerLoader` 字节加载的新引用。`UnresolvedAnalyzerReference` 不替换。
- **读闸门**：analyzer 字节读取与依赖探测都走「受信根 ∪ 工具链根」谓词（与 Amendment 6/10 同一接受集合）；不在集合内的路径在物化时抛 `UnauthorizedAccessException`，不读盘。
- **加载隔离**：每条路径一个可卸载 `AssemblyLoadContext`；默认上下文已能满足的依赖（`Microsoft.CodeAnalysis`、BCL 等）返回 null 交回宿主绑定，保证 `ISourceGenerator`/`DiagnosticAnalyzer` 类型身份一致。
- **刷新面**：写操作提交 epoch（`CommitEpochWithFSharpSnapshot`）时按 `(Exists, Length, LastWriteTimeUtc)` 指纹 re-stat 每条 analyzer 路径；变化的引用换新 loader 实例重建（新引用与旧引用比较不等，solution diff 才生效），未变化的引用原样保留。指纹依赖"重写必然触碰 mtime"；同长度且同 mtime 的字节替换（如保留时间戳的拷贝工具）会漏检——作为已知限制接受。
- **analyzer DLL 缺失不降级**：文件消失的已物化引用保留（已加载字节仍可用），不引入新失败面。

## Amendment 12：Analyzer config 加载图门禁

MSBuild 可从项目目录及其父目录继承 `.editorconfig` 和 `.globalconfig`。实际加载的 analyzer config 文档与其他文档一样，只可位于受信根或既有工具链根内；工具链根只授予读取，不授予写入权限。若配置文件位于工作区根外，用户须显式选择并配置可信的窄范围目录，不因继承自动信任父目录。
