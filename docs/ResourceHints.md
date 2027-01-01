# Smoother StS2 资源提示 v1 / Resource hints v1

从 1.1.0 起支持资源提示。普通玩家无需更改设置。单人开局时，原有的「提前加载战斗资源」同时控制资源提示、战斗贴图学习和相关预载。自适应代码编译独立运行。

## 大多数模组可以直接使用

普通作者可以保留现有加载逻辑。玩家使用 1.1.0 或更新版本时，Smoother 会根据已启用模组、实际注册的战斗回调和本机学习记录选择候选。无需添加依赖、填写清单或改动设置。自动发现有范围和预算限制，第一次打到某个效果时仍可能卡顿。

只有在重复测试中发现某项耗时、确认资源属于自己的模组，且现有流程没有覆盖时，才值得试下面的提示。先比较有无提示时**同一场战斗的慢帧**，再决定是否保留。工具显示已持有图片只能说明它进了缓存。

## 可选的小图提示

打开 [离线清单生成器](author-kit/Smoother.html)，从主 PCK 中挑选战斗常用图片。将生成的 `smoother.txt` 放在作者自己模组的主清单旁边，无需重新打包。详见 [简单接入说明](author-kit/README.md) 和 [给 agent 的说明](author-kit/Agent.md)。游戏会递归扫描目录内的 JSON，请勿把高级清单放在模组目录里当作散装 JSON。

简易文件只添加图片提示，不会关闭已有的预热或接管演出。它仅使用剩余额度，在游戏和其他已知加载队列之后处理，优先避开命中、在途和自管的路径。读取已加载模组的固定文件名，通过游戏的 ModStorage 获取文本。因目前游戏接口只能整包读取文件，接入方的标准主 PCK 会被以只读方式检查目录、导入信息和纹理头，不执行文件中的代码，也不重新挂载。简易文件只在具备相应接口的新版游戏生效。

## 角色作者也可以只加一行 C#

把下面一行放到**定义角色类的 C# 程序集**中，写在文件顶层、命名空间之前。替换模组清单的 `id` 和文件路径。每个资源一行。

```csharp
[assembly: System.Reflection.AssemblyMetadata("Smoother.Resources.v1", "res://ExampleHero/art/energy.png")]
```

只需 .NET 自带的程序集标记。无需引用 Smoother DLL、调用注册函数、检查加载顺序或添加前置。未安装 Smoother 时这些标记没有行为。使用可选功能的模组仍应能自行完成正常加载。

## 多角色、皮肤或纯资源包

将 [smoother.json](../examples/smoother.json) 作为原始 UTF-8 文本放进已有 PCK 的 `res://<清单 id>/smoother.json`。请确认打包后这个文件名仍可通过 Godot FileAccess 读取。可以单独使用 JSON，也可以和程序集标记一起使用。

```json
{
  "version": 1,
  "resources": [
    "res://ExampleHero/art/energy.png",
    {
      "path": "res://ExampleHero/effects/start.tscn",
      "characters": ["EXAMPLE_HERO"],
      "priority": 80,
      "kiB": 3072
    },
    {
      "path": "res://ExampleHero/art/pooled.png",
      "managed": true
    }
  ]
}
```

| 字段 | 含义 |
|---|---|
| `version` | 必填整数 1。其他版本跳过。 |
| `resources` | 数组，每项是完整路径，或含 `path` 的对象。 |
| `characters` | 可选的精确 `CharacterModel.Id.Entry` 数组，区分大小写，最多 32 项。省略时只匹配本模组程序集定义的角色。皮肤、纯资源包、共享前置请指定目标角色。 |
| `priority` | 整数 0–100，默认 50，较大的数先处理。只影响提示入选，不改变游戏必需资源的顺序。 |
| `kiB` | 估算驻留成本，建议计入图集和依赖。贴图至少按 512 KiB 计，其他资源至少按 2048 KiB 计。单项上限 24576 KiB。 |
| `managed` | 默认 false。设为 true 表示该路径由作者自行管理，在本轮提示、学习和相关预载队列中让出该路径。不会卸载已有资源，也不阻止游戏及其他模组的正常加载。 |
| `handlesStages` | 可选的顶层布尔值。仅当所选角色由该模组定义、这份清单处理完成且无被拒项，至少有一个适用并实际存在的自有 `.tscn` 声明时，true 才停用旧演出发现器。只有能完整接管演出时才设置。默认保留旧兼容路径。 |

**建议从一到三项开始。** 优先选择高复用、小体积、会在首次出牌或特效播放时同步加载的资源。已有对象池的项目可以用 `managed` 声明。不要列出全部立绘、音视频或只在剧情结尾出现的内容。

## 已有资源实例的可选接入

已有共享资源工厂的模组，可按 [OwnerCache.md](author-kit/OwnerCache.md) 把小型适配器编进自己的程序集。入口是 `SmootherIntegration.OwnerCacheV1`，含两个常量和一个 `public static Godot.Resource Prepare(string hero, int index)` 方法。它只在符合条件的单人首战准备阶段有机会执行。作者仍负责实际使用、按需回退及释放。Smoother 不为第三方管理节点或强制发出渲染请求。

默认接入仍是一个 `smoother.txt`。松散文件、包内 JSON 和诊断报告都不能指定回调。普通玩家和未接入作者无须安装 SDK、添加前置或编译示例。

## 缓存变化和依赖核对

单人模式开启「提前加载战斗资源」后，后台读取已加载模组的标准主 PCK 目录。对长帧候选先独立校验导入信息和纹理头，再执行常规目录扫描。文件检查不占用主线程，首战可操作时仍未完成的候选会跳过。角色所属包和直接前置优先，也给无依赖声明的独立皮肤留名额。日常模式至多观察 640 条本包图片路径，前两场各在可操作时和结束时检查一次，单次软限 1.2 ms。工作线程仅处理路径和数据，所有引擎状态查询都在主线程。不会为了补样本而等待后台索引。

- **重复出现的小图**。前两场的开场检查均不在缓存、结算时两次都在的图片，可获得下一次匹配单人开局的低优先级试用。最多 6 张，单张估算至多 1 MiB，合计 2 MiB，与简易清单共用上限。只有自动路径实际持有了这张图，且首战释放后第二场开头未缓存、结束时再次出现，同一来源的图片才可多试一局。这次额外机会用完后需重新满足两场条件。作者接管、首战单独命中或只打了一场都不会延长。旧版忽略额外机会，原有学习记录仍可读取。
- **长帧附近新观察到的贴图**。只在单人首战首次可操作后生效。按帧间隔调整阈值，扣除托管 GC 暂停。遇到明显长帧时，短时分批核对开场缺少、现在已经缓存的压缩贴图。此时只查询缓存，不发起加载。每场最多 12 次，单次每帧检查不超过 32 个候选，检查的软时间预算为每帧 55 微秒、首战累计 10 毫秒。调用已经开始时不会强行中断。长帧和新贴图的时间邻近只用于筛选候选，不能证明卡顿原因或单张加载耗时。
- **下次准备**。当前角色、游戏与所加载的模组组合一致时，优先保留游戏计划、作者声明、现有主缓存漏载和卡面请求。复查来源包、目录归属、导入信息、纹理头、估算和资源状态。单张估算不超过 1 MiB 的图片仍需两战证据。长帧候选只接受超过 1 MiB 且至多 6 MiB 的压缩贴图，最多 4 张且合计不超过 14 MiB，服从原有 24 MiB 共享额度及队列容量。在首战准备期交给已有异步加载队列，首次检测到可操作后停止提交剩余的试用项。取回时再检查实际路径、类型、场景独占标记和尺寸估算，结果不一致时放弃额外保留。试用项不会为自己挤掉已保留的卡面。首战结束后只释放本模组增加的引用。不会直接预读第三方脚本、骨骼或场景，也不会要求作者填写额外文件。
- **续用与过期**。默认只试一次。长帧候选若准备完成，在同一对象上间隔观察到至少两次高于开场的引用计数，才可在下局继续入选。最多连续四次，随后重新观察。引用数变化不保证发生过绘制或改善了帧率。资源历史仅增加包 ID、路径、估算、试用年龄和类别，不保存对象标识、出牌记录或玩家数据。旧版主缓存学习及其评分规则保持独立。

诊断模式额外巡查最多 3,072 条路径，优先轮询角色与直接前置。回到菜单后，成功写入的 `smoother-first-use-v1.json` 可交给[离线工具](author-kit/README.md)。报告不自动写成清单。工具把实际观察到缓存变化的上层资源、包内静态依赖和仅由图片引用推断的场景分开列出。观察不代表计时，缓存路径也不能唯一确定实际调用者。

## 生命周期和边界

- 读取已加载模组的声明。仅在单人、游戏允许预载且模组预载功能可用时处理。联机跳过这条扩展路径。不会自动启用禁用的模组。
- 路径区分大小写，必须位于声明方的 `res://<id>/` 下。长度最多 256 个字符，不能包含反斜杠、父目录、额外协议或控制字符。资源必须已随模组提供。支持小写 `.png .webp .ctex .jpg .jpeg .exr .tscn .tres .res .ttf .otf`。仅推荐可在开局安全加载的资源，场景不会由 Smoother 实例化。Godot 加载资源时仍可能加载其依赖。
- 每份 JSON 上限 32 KiB、64 项，程序集标记最多 64 项。优先检查角色所属模组，最多检查 128 个已加载模组。发现耗时和加载耗时分别设有软上限，无法中断已开始的引擎调用。
- 玩家无需安装作者提供的额外前置。重复路径合并，`managed` 优先。同路径有实战漏载证据时沿用作者优先级，由游戏的开局队列加载。其他提示在加载期串行准备，避免并发解析重叠资源树。
- 新声明与学习合计上限 24 项、估算 24 MiB，纯学习候选最多 8 张、估算 8 MiB。作者明确声明的同路径仍按声明占用总额度，不挤占学习名额。含历史字体和演出兼容项在内最多 96 个路径。新声明同步加载软预算 80 ms，原有兼容流程整体软预算 2 秒。预算用于控制选择，实际显存、系统内存和单次同步加载耗时可能更高。
- 游戏主缓存的漏载学习只在主线程处理合格的可复用压缩贴图。同一张图在两个不同战斗中漏载，或一次耗时达到 0.75 ms，才有机会在下次开局入选。两次同场访问不算两场。不学习脚本、场景、音频或任意文件。
- 历史按角色、游戏和实际加载的模组版本分组。最多 8 组，每组最多 24 条。单次慢加载通常试一次。第一次因数量、估算大小或加载时间预算被跳过，或提交后在战斗中确认有读取需求时，最多再给一次机会。重复漏载按四次实战开局重新判断。预算递延和读取信号都不会无限续期。继续读取原有记录。记录路径、估算大小、耗时、次数、年龄和可选的包 ID 或结果标记，无出牌序列、存档内容或玩家身份。退出本局时只放开 Smoother 自己持有的引用。

- 简易清单最多占用其中 8 项和估算 8 MiB，只在有余量时提交。发现和实际加载分别设置 60 ms 和 16 ms 软预算。首战结束后丢弃额外持有的引用。普通战斗小图复用槽位在战斗结束时按最近使用和压力回收，每次最多释放 4 份。不会删除其他模组的缓存。
- 自适应 JIT 只向工作队列提交当前可解析的历史，按完整方法身份合并重复编译任务。战斗中再次触发编译的方法在下一轮提前，已停用模组的历史在容量允许时保留在队尾。

## 验证是否接入成功

简易文本在 `godot.log` 中直接提供 `TextureSheet mod=<id>` 结果，不需要额外开关。`joined` 表示路径已在游戏原队列，或同一路径的另一个请求已经提交或持有。`managed` 单列作者自管。只有同名而未获额度的路径计入 `budget`，已有缓存、忙碌和失败分别记录。

仅开发排查时需要开启「启用故障排查日志」并重启。进入目标角色的一局并正常返回主菜单，在诊断日志中查找 `RunAssets hero=` 和 `ResourceHints learned`。核对角色标识、独立准备并持有的声明数 `declared`、有学习证据的队列提交数 `learned`、拒绝数 `rejected`、旧演出发现器是否已让位 `handlesStages` 以及本局样本数 `samples`。`submitted` 表示提交给游戏的路径数，不等于节省的帧数。不开诊断也会学习。

`submitted` 按唯一提交路径统计。战斗中主缓存返回压缩贴图记为 `returned`，之后同一路径又发生符合条件的同步漏载则改记 `missedAfterSubmit`。缺少证据的记为 `unobserved`，直接走 ResourceLoader 的读取可能不在观测范围内。`deferred` 为独立的预算递延数。返回信号会短期影响自动候选排序，观察不到时保持自然老化。这些计数无法证明已绘制或完全避免了等待。旧版开发包会跳过含结果标记的行，未标记记录仍可用。

支持 ModStorage 时，在本机账号的 `mod_data/sts2perfcompatfix-*/data/` 下查看 `logs/hitch_diag_*.log`、`resource-usage-v1.json` 和 `smoother-jit-v1.cache`。BaseLib 的设置文件位置沿用 BaseLib 自己的规则。旧版 JIT 文件只在首次迁移时读取，旧文件会保留。旧游戏无 ModStorage 时，贴图历史保存在本次进程中，JIT 和日志沿用旧位置。

---

## English quick start

Resource hints are available starting with version 1.1.0. Players need no new setting. The existing **Preload combat assets** option controls resource hints and texture learning. Code warmup remains independent.

Most authors can leave their mods unchanged. Smoother uses active mods, registered combat callbacks and local observations. No dependency or manifest is required. Automatic coverage is bounded and a first encounter can still hitch.

Consider hints only for a repeatable pause involving an asset your mod owns that existing loaders miss. Compare slow frames in the same encounter with and without the hint. A retained texture alone does not demonstrate a gain.

For small textures, use the [offline generator](author-kit/Smoother.html). Place only its `smoother.txt` beside the mod manifest. See the [quick start](author-kit/README.md). Do not place loose resource JSON files next to mod manifests.

Alternatively, use the [one-line attribute](../examples/ResourceHints.cs) in the assembly that defines your character, or ship the [example JSON](../examples/smoother.json) as a plain UTF-8 file at `res://<manifest id>/smoother.json` in your existing PCK. Replace the example id and paths. No Smoother reference, registration callback or load-order dependency is required. Keep your normal loading code.

- A resource string defaults to characters defined by the declaring mod. Skins, shared libraries and asset-only mods should set `characters` to exact, case-sensitive `CharacterModel.Id.Entry` values. Only declare resources under your own id.
- Set `priority` from 0 to 100 (default 50) and estimate resident cost including dependencies with `kiB`. Use `managed: true` on an entry you already manage. Use the root flag `handlesStages: true` only when the character owner takes responsibility for all stage preparation. It requires a fully processed document with no rejected entries and an applicable, existing `.tscn` under the owning mod.
- Hints are optional, deduplicated and bounded. Single-player only. Each document can contain 64 entries in 32 KiB. Hints and learned textures share up to 24 entries and an estimated 24 MiB. Only purely learned requests consume the smaller allowance of 8 entries and an estimated 8 MiB. An explicit declaration keeps its priority and counts once against the shared budget. Actual memory costs can vary.
- The main-cache learning path uses observed synchronous texture misses. A single slow miss can earn one extra trial if its first attempt lost the budget or showed actual combat demand. Subsequent qualifying misses take precedence over a return. History is local to the account on builds with ModStorage. Diagnostics are optional. Search `logs/hitch_diag_*.log` in the mod's data folder for `RunAssets hero=` and `ResourceHints learned`.
- In the diagnostic summary, `returned` records a texture returned by the main cache in combat. A subsequent eligible synchronous miss moves it to `missedAfterSubmit`. The remaining submitted paths are `unobserved`. A returned texture alone does not prove that it was drawn or saved frame time.

### Optional owner cache and observations

Use [OwnerCache.md](author-kit/OwnerCache.md) only if the mod already shares a resource through its own cache. The opt-in source adapter can prepare that same object during first combat setup. Keep the original lazy path, lifetime and cleanup. Files cannot specify a method to execute.

The first two solo fights retain their opening and closing checks. Images missing at both openings and present at both endings can qualify for one trial on the next matching run. Up to six share the sheet budget, at most 1 MiB per image and 2 MiB combined. A trial can earn one extra run only if the automatic loader actually held the image in fight one and a fresh cache arrival from the same pack was observed in fight two after release. It must be absent at the second opening and present at its end. An author hint cannot earn that extension. Another trial then requires two new observations. Older readers skip extended entries.

In the first solo fight, unusually long frame intervals after subtracting managed GC pauses can trigger short, bounded checks for newly cached compressed textures. Frame timing applies to the whole frame. It cannot identify the cost of an individual asset. The check itself requests no loads.

On a later matching run, the mod verifies pack ownership, import metadata, size and current requests again. The background index worker prioritizes these checks. The main thread does not wait for an unfinished file check. Images estimated at 1 MiB or less still require evidence from two fights. Up to four compressed textures larger than 1 MiB and no larger than 6 MiB each can use spare capacity in the existing asynchronous combat setup queue, at most 14 MiB combined within the shared budget. No new optional request is submitted after the opening check. Regular portrait requests take precedence. Changed paths, incompatible types, scene-local resources and changed size estimates are rejected at handoff. Only the mod's own extra references are released at combat end.

A trial can be extended when two spaced observations show additional references to the same instance. After at most four runs, the mod requires fresh evidence. References do not establish that an asset was drawn. The automatic path never selects scripts, skeleton data or scenes for loading. Authors do not need to add any files or change existing preload code.

Troubleshooting mode can also produce a small local `smoother-first-use-v1.json` report on return to the menu. Use the [author kit](author-kit/README.md) to check it against your main pack. Check timestamps and asset overrides. A cache transition cannot identify the caller, establish render cost or attribute a hitch.
