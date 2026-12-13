# 本次改动说明（PCL 功能移植 + 缺陷修复）

本文件记录一轮集中的移植与修复：从中移植了两个 PCL 功能投票里呼声高、实现成本低的功能，
把内存优化整体换成 PCL 的真实算法，并修掉了一批在代码审计中确认的缺陷。

## 一、内存优化：换成 PCL 原版算法

原先的实现是「按物理内存总量分档」，属于本项目自己编的近似；现在整块替换为 PCL 的原始逻辑。

### 堆大小：`GetRam` 的四阶段预分配

来源：Plain Craft Launcher 2，`PageInstanceSetup.xaml.vb:240` / `PageSetupLaunch.xaml.vb:273`。

关键点：PCL 依据**可用物理内存**（不是总量）分配，并按 Mod 数量抬高目标值。

```
可用内存先向下取整到 0.1 GB
可装 Mod 的版本：
   最低   = 0.5 + Mod数 / 150
   T1     = 1.5 + Mod数 / 90      ← 勉强能带动
   T2     = 2.7 + Mod数 / 50      ← 基本没问题
   T3     = 4.5 + Mod数 / 25      ← 大量材质/光影
OptiFine 版本：0.5 / 1.5 / 3 / 5
普通版本：     0.5 / 1.5 / 2.5 / 4

阶段一 0 → T1      拿走 100%
阶段二 T1 → T2     拿走剩余 70%
阶段三 T2 → T3     拿走剩余 40%
阶段四 T3 → T3×2   拿走剩余 15%
结果取 max(累加值, 最低值)，四舍五入到 0.1 GB
```

实现在 `MemoryAdvisor.GetRamAuto`，并有单元测试 `GetRamAutoMatchesPclStages` 锁定：
4 GB 可用 + 普通版本 → 2.9 GB；1 GB 可用 → 1.0 GB。

### GC 参数：按 Java 版本选收集器

来源：`ModLaunch.vb:1321-1369`。

- 策略 `LaunchAdvanceGC` 五档，与 PCL 一致：自动 ZGC / ZGC-or-G1 / 仅 G1 / 不指定 / 优化的 G1
- Java 15+ 才有 ZGC，21/22 需要显式 `-XX:+ZGenerational`（23 起默认分代）
- ZGC 需要 Windows 10 1809+，否则强制回退 G1
- 「优化的 G1」就是 PCL 的那一组：`G1NewSizePercent=20`、`G1HeapRegionSize=32M`、
  `MaxGCPauseMillis=50`、Java 12+ 的 `Min/MaxHeapFreeRatio`、Java 8 的 `ParallelRefProcEnabled`
- 应用前先按 PCL 的正则剥掉旧的 GC 参数，重复应用不会叠加出冲突参数

**有意保留的差异**：PCL 不设置 `-Xms`，本项目也保持这一点——把初始堆顶到最大值会让
内存紧张的机器启动更慢。`MinMemoryMb` 仅作为展示/兜底保留。

### 算法没有覆盖到的部分

PCL 启动前调用的 `PageOtherTest.MemoryOptimize` 在开源版里是空实现
（"为便于维护，开源内容中不包含百宝箱功能……"），因此这里**不做**进程内存整理，
只移植了可查证的分配算法与 GC 策略。

## 二、新功能一：Minecraft 实时日志窗口

对应 PCL 功能投票 [#9497](https://github.com/Meloong-Git/PCL/discussions/9497)。

- `GameSessionRegistry` 统一登记所有运行中的游戏进程，任何页面启动的游戏都能被看到
- `LiveLogWindow` 独立窗口：跟随会话、按级别过滤（全部 / 信息+ / 仅警告 / 仅错误）、
  关键字搜索、自动滚动、暂停刷新、清空、导出可见行、结束进程
- 日志行带序号、时间戳和级别（由 `GameLogLine.DetectLevel` 从 `[main/WARN]`、
  异常栈等特征推断），窗口内按级别着色
- 缓冲上限 5000 行，UI 侧每 90 ms 批量刷新一次，避免刷屏 Mod 卡死界面

入口：实例页「实时日志」按钮。

## 三、新功能二：缺失前置 Mod 检测

对应 PCL 功能投票 [#6633](https://github.com/Meloong-Git/PCL/discussions/6633)。

- `ModDependencyReader` 解析四类元数据：`fabric.mod.json` 的 `depends`、
  `quilt.mod.json` 的 `quilt_loader.depends`、Forge/NeoForge 的
  `[[dependencies.xxx]]`（兼容 `mandatory` 与 `type` 两种写法）
- `ModDependencyScanner` 比对「声明的 id」与「目录里实际提供的 id」，
  输出缺失项及其被谁需要；**禁用的 Mod 既不贡献需求，也不满足需求**
- 游戏与加载器自带 id（`minecraft`、`java`、`fabricloader`、`forge`、`neoforge` 等）
  永远不算缺失
- 在线阶段用 Modrinth `POST /v2/projects` 一次批量解析真实项目名，
  可一键安装（安装时沿用现有 `ModInstaller`，自动连带它自己的前置）

入口：Mod 管理页顶部常驻面板。

## 四、修掉的缺陷

| # | 位置 | 问题 |
|---|---|---|
| 1 | `LaunchArguments.cs` | 命令行预览含明文 access token，改为构建时即脱敏 |
| 2 | `DownloadEngine.cs` | `_total` 跨批次不清零，第二阶段进度从 50% 起步且永不到 100% |
| 3 | `LoaderService.cs` | `FindGeneratedVersion` 用 `Contains("forge")` 匹配，装 Forge 可能拿到 NeoForge 的 profile |
| 4 | `InstanceImporter.cs` | 导入时对任何加载器都拼 `neoforge-` 前缀，Fabric/Quilt 实例指向不存在的版本 |
| 5 | `VersionInstaller.cs` | 原生库解压存在 Zip Slip；损坏 jar 被静默吞掉，改为跳过越界条目并记录警告 |
| 6 | `AppUpdater.cs` | 更新包解压存在 Zip Slip；`.bak` 残留会让替换成功判断误判 |
| 7 | `TerracottaService.cs` | 启动超时后不杀进程，之后一直起不来（端口与文件被占） |
| 8 | `NetworkViewModel.cs` | `TcHasUrl` 无变更通知，直连地址永远不显示；轮询 Timer 未退订 |
| 9 | `AgentSession.cs` | `EnableTools=false` 时高风险工具绕过审批直接执行 |
| 10 | `AgentViewModel.cs` | 切换提供商后仍复用旧会话/旧密钥；清空 API Key 无法真正删除 |
| 11 | `AgentView.axaml` | 「聊天 / 翻译」用 `!CodingMode` 单向绑定，切不回去 |
| 12 | `EnvironmentDeployViewModel.cs` | 部署按钮可重复触发、版本列表硬编码 8 个版本 |
| 13 | `GlassCard.cs` | 属性变更不触发重绘，自动降档后外观不变 |
| 14 | `MainWindow.axaml.cs` | 导航选中胶囊用 StackPanel 坐标，偏移错误压住文字 |
| 15 | `MainWindow.axaml` | 自定义 ComboBox 模板丢掉了 `PlaceholderText`，空下拉框只剩一个小方块 |
| 16 | 全局样式 | `primary` / `ghost` / `field` 只定义在主窗口作用域，独立窗口与弹窗样式失效 |

## 五、第二轮：审计剩余项

第一轮修完高危项后，继续处理了审计报告里余下的中低优先级问题。

| # | 位置 | 问题 |
|---|---|---|
| 17 | `SecretStore.cs` | 解密失败时静默清空字典，下一次 `Save()` 会把用户所有 API Key **彻底覆盖掉**。改为不可写 + 隔离备份 `.corrupt-<时间>`，并提供显式 `ResetUnreadableStore()` |
| 18 | `VersionListService.cs` | 本地版本 JSON 命中即永久复用，Mojang 后续修订的资源索引/下载地址永远不生效。改为 7 天新鲜度 + 临时文件原子写入 |
| 19 | `JavaScanner.cs` | 每个候选都串行起一个 `java.exe` 探测，首次启动要等几十秒。改为 `Parallel.ForEachAsync`（并发 4）并显示进度 `n/m` |
| 20 | `AgentViewModel.cs` | 每个 token 都重建整串并重排整段文本（O(n²)）。新增 `StreamThrottle`，80 ms 合并一次刷新 |
| 21 | `AgentView.axaml.cs` | 只在 `DataContextChanged` 退订，反复进出页面会累积 `CollectionChanged` 处理器；滚动也改为合并排队 |
| 22 | `AgentViewModel.cs` | 每次建会话都覆盖全局 `Tools.QuickChat` 闭包，翻译/推荐工具一直用旧 provider 且旧实例无法回收。改为调用 `AppServices.QuickChatAsync` |
| 23 | `LocalModelCatalog.cs` | 分片下载失败后残留 `.part.N`，下一个源续传偏移不匹配，4 GB 模型永远下不完。失败即清理分片 |
| 24 | `LocalLlamaService.cs` | `Unload()` 同步等加载锁，UI 线程调用会冻结到模型加载完。新增 `UnloadAsync()` 并在调用点改用 |
| 25 | `LauncherTools.cs` | `read_log` 取全局最新的 `game-*.log`，多实例时诊断到别的实例。改为优先读实例自己的 `logs/latest.log` |
| 26 | `WindowSizing.cs` | 拿 `GetWindowRect`（外框）和 `ClientSize * scale`（客户区）直接比，差了边框宽高，正常窗口也被"校正"成过小。改用 `AdjustWindowRectEx` 换算，且只在偏差超 30% 时才纠正 |
| 27 | `LanDiscovery.cs` | 绑定/加入组播失败时静默返回空列表，UI 误报"没有发现房间"。改为返回 `(Servers, Error)` 并提示端口占用 |
| 28 | `TerracottaService.cs` | tar 解压用 `Path.GetFileName` 压平目录，同名文件互相覆盖。改为保留层级 + Tar Slip 校验 |
| 29 | `NetworkViewModel.cs` | `ResetRoomAsync` 没清 `_lastIndex`，陶瓦复位后 index 从 0 重数，后续状态全被当成乱序丢弃 |

### 过程中自己引入又修掉的问题

- `WindowSizing` 一开始用了 `GetWindowLongPtr64`，这个导出在 user32.dll 里根本不存在（64 位下 `GetWindowLong` 本身就是指针宽度），一启动就抛 `EntryPointNotFoundException`，已改为正确的 `EntryPoint` 映射。
- `MainWindow.axaml` 曾用 PowerShell 正则批量删样式块，破坏了文件编码与 XML 结构；已从 git 恢复后改用精确编辑。教训：**不要用脚本改写含中文的源文件**。

## 六、验证

```
dotnet build MonoLauncher.slnx -c Release   # 0 error
dotnet test  MonoLauncher.slnx              # 66 passed, 0 failed
```

新增测试覆盖：PCL 四阶段分配、滑块步进换算、GC 选择与参数集合、托管参数剥离、
Fabric 依赖解析、内置 id 过滤、禁用 Mod 不参与比对、日志级别识别、
SecretStore 往返/损坏保护/重置后恢复可写。
