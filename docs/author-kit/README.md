# Smoother StS2 · 贴图清单工具

这是一套给模组作者的可选工具。**玩家不用安装它。** 以下功能从 Smoother StS2 1.1.0 开始提供。使用普通贴图清单无需新增前置或改代码。

**先确定是否需要清单。** 大多数模组可以直接使用自动优化。只有定位到一张会反复拖慢战斗、且现有加载流程无法及时覆盖的自有小图时，再考虑这条路径。建议每次只试一项，用相同出牌顺序做对照。没有观察到改善就可以省掉这份文件。

## 确认需要小图提示时

1. 在模组目录外双击打开 **Smoother.html**。把自己发布用的主 `.pck` 拖进去，也可以同时选主清单。文件只在本机读取。
2. 新角色选「本模组的角色」。皮肤、共享前置或资源包选「皮肤或指定角色」，填游戏里的角色 ID，例如猎手 `SILENT`、愚者 `FOOL`。请使用角色的 `Id.Entry`，避免误填显示名称或模组 ID。
3. 选 1～3 张经常在战斗中第一次使用的小图，下载 **smoother.txt**。如果原来已有清单，可一并拖入检查。不要为了凑够数量而加图。
4. 只将这个文本文件放到你自己模组的主清单旁，和模组一起分发。检查文件扩展名，确保没有多出的 `.txt` 或下载编号。保留原来的代码、资源包和预热流程。

```text
MyHero/
  MyHero.json
  MyHero.pck
  MyHero.dll
  smoother.txt
```

### 手填也可以

UTF-8，每行一个真实图片路径。以角色类在本模组内、资源路径是 `res://MyHero/art/hit.png` 为例，文件里只需写一行。

```text
art/hit.png
```

目录和模组 ID 不同时使用完整的 `res://` 路径。下面的示例用于给愚者皮肤准备两张图。

```text
@FOOL
res://my_skin/ink/spark.png
res://my_skin/ink/drop.png
```

示例名仅供说明，路径必须确实存在于你自己的主 PCK 中。空行和以 `#` 开头的注释会跳过。角色限定只能写一次，放在第一行有效内容。去掉清单并重启即可取消这些额外提示，无须恢复其他文件。

## 可选的战斗筛选

不知道选哪几张时，可把主 PCK 和**一份**配套报告拖入 [Smoother.html](Smoother.html)，或打开主包后点「用首次加载报告或日志筛选」。工具只在本机读取文件。两种资料都可用来缩小范围，普通接入无需生成任何报告。

### 用小报告找线索

使用 Smoother StS2 1.1.0 或更新版本。开启「提前加载战斗资源」和「启用故障排查日志」，重启，在单人模式用目标角色打完前两战并正常回到主菜单。到当前存档的 `mod_data/sts2perfcompatfix-…/data` 目录找 `smoother-first-use-v1.json`。这是最近一次成功写入的报告，核对时间、角色与测试版本，另存后即可关闭排查日志并重启。请勿把报告放进模组目录，游戏可能将独立 JSON 当作模组清单。

- 报告只记录角色标识、战斗数、包 ID、资源路径和出现次数。上限 64 KiB、32 条。观察范围有限，短暂出现的资源可能漏掉。开场没进缓存、随后出现，只能说明缓存状态发生了变化。不能据此确定第一次调用、耗时、最终绘制、实际加载者或哪个模组造成卡顿。
- 页面仅筛选能与所选主包对应的候选。标记显示观察到几场、结算时还在几场。作者仍需核对源码、包覆盖和已有缓存。没有可靠依据就保持原样。报告不会自动勾选图片、套用角色或创建文件。

### 已有详细游戏日志时

1. 在隔离的测试环境用一次 `--verbose` 启动参数，完成目标角色的单人战斗并获胜，正常退出。下一次计时或日常游玩去掉这个参数。详细日志会产生额外开销，不能用来评估帧率。
2. 将这次完整的 `godot.log` 与主 PCK 一起拖入离线页面。也可以先打开主包，再点「用首次加载报告或日志筛选」。日志应为 UTF-8，最大 32 MiB。文件只在本机读取，无须上传或放进模组目录。
3. 页面只显示候选并标注命中场次、首次加载行号。仅在候选对应一个角色时提示日志中的角色标识。如为共享前置或皮肤，请核实标识后点「确认只用于 @角色」，也可以直接手填。选择由作者决定，工具不会自行套用角色。点击「查看全部贴图」可以回到原列表。

筛选要求日志中恰有一次与主包同名的加载记录，能配对战斗创建和胜利记录，且只观察到一个出牌者。只看主包目录里已经通过校验的图片。全部加载记录中首次出现的那一条，须落在这场战斗某次出牌后 64 行内。菜单、进场阶段已经出现过的路径会被排除。会跳过结算边界之后、证据不全或无法匹配的记录。日志格式、模组输出量和战斗时长都会影响覆盖率。

一条加载记录只能说明引擎当时尝试了加载。它不能证明贴图实际绘制、触发卡顿或由哪个包最终提供。若有多个模组覆盖同一路径，请先核实最终资源及原有预热。没有合适候选时，保留现有设置即可。

## 进阶作者如何找出整份资源

导入任一种资料后，可展开「进阶作者 · 查看骨骼与场景线索」。有些特效在首次播放时还要解析骨骼文件、图集或粒子场景。只看一张图会漏掉这些开销。此页只给出引用关系和观察依据，不会自动写入、运行或替作者接管资源。

- 工具只检查主包内以清单 ID 为根目录的标准文本资源。它支持部分由一个 Spine 骨骼文件和一个图集构成的 `.tres`，以及部分引用本包图片、着色器或嵌套资源的 `.tscn`。沿本包文本引用最多向下追两层，遇到循环即停止。导入记录和图片头必须能通过校验。详细日志按同次出牌的加载顺序关联，小报告单独列出缓存变化与静态依赖。静态引用不能证明资源已被载入。遇到明显脚本引用、无法识别的依赖或超过检查预算时跳过。
- 每份资料最多详细检查 32 个候选，文本检查总量不超过 1 MiB。小报告中若有至少两张图同时被某个本包场景引用，工具会用剩余名额列出最多 8 个可能相关的场景。它们标有「未观察到场景本身」。不同场景可以引用同一组图，不得据此自动选择其一。图片估算只按图片尺寸计算，不包含骨骼数据、着色器、其他材质和运行时对象。这些线索不保证内容完整，也不能用于判断资源是否适合在加载时执行。仍需由原作者检查脚本、依赖和资源生命周期。
- 普通 `smoother.txt` 继续只收小图。高级作者可在自己的源码中核实资源，在自己已有的主 PCK 内用 `res://<清单 id>/smoother.json` 进行可选声明。必须确保这个路径能读到原始 UTF-8 文本。不要在模组目录直接放独立 JSON，游戏可能把它识别为模组清单。不要覆盖已有高级提示，也不要同时重复提示同一资源和它的依赖。没有充分依据时保留原有做法。

例如作者已确认 `res://MyHero/fx/shield.tres` 可以在加载阶段准备，且自行核算了依赖开销，才可以参考下列高级格式。请换成自己的资源、角色 ID 和估算值。配置错误时应保留原来的按需加载逻辑。

```json
{
  "version": 1,
  "resources": [
    {"path": "res://MyHero/fx/shield.tres", "characters": ["MY_HERO"], "kiB": 4096}
  ]
}
```

高级提示与自动学习共用最多 24 项、估算 24 MiB 的预算。非贴图条目的最低计价为 2 MiB。打包后应在隔离副本中检查进场时间、首用、卡面、退出和内存压力。没有必要为了使用此选项而新增前置、接管其他模组或引入脚本。

## 已有自己的共享缓存时

若同一个着色器或共享资源由模组自己的工厂创建、缓存和复用，可对照 [OwnerCache.md](OwnerCache.md) 评估提前调用。此项需要修改并编译自己的源码。普通贴图接入只用 `smoother.txt`。不要把 `OwnerCacheV1.cs.txt` 放进游戏，不要为了套模板新建缓存或改掉按需加载逻辑。

## 给 AI 编程助手

可以直接将下面一段连同 [Agent.md](Agent.md) 交给它。

> 请根据本模组实际战斗加载点和主 PCK 检查是否值得接入 Smoother。参照 Agent.md，用配套工具列出和验证可用图片。只允许在我的模组清单旁新增一个 smoother.txt，不要修改现有预热、代码、依赖、清单、PCK 或其他模组。已有文件先只读检查。确认不了对应角色、真实图片或优化价值就不要猜。最后告诉我新增内容和依据。

若已有 Node 18+，可以从**工具所在目录**运行以下命令。用实际路径替换示例，`--list` 可加关键词，省略关键词会列出前 40 张。创建操作会拒绝无效路径、重复项、超额清单或已有同名文件。

```powershell
node check-smoother.cjs "D:\Mods\MyHero\MyHero.json" --list hit
node check-smoother.cjs "D:\Mods\MyHero\MyHero.json" --suggest "D:\Test\godot.log"
node check-smoother.cjs "D:\Mods\MyHero\MyHero.json" --parents "D:\Test\godot.log"
node check-smoother.cjs "D:\Mods\MyHero\MyHero.json" --suggest "D:\Test\smoother-first-use-v1.json"
node check-smoother.cjs "D:\Mods\MyHero\MyHero.json" --parents "D:\Test\smoother-first-use-v1.json"
node check-smoother.cjs "D:\Mods\MyHero\MyHero.json" --create "res://MyHero/art/hit.png"
node check-smoother.cjs "D:\Mods\MyHero\MyHero.json" --check
```

`--parents` 只读，列出已关联的骨骼与场景线索。`manual` 表示工具在主包里找到了该模组目录下的高级提示文件。`imageKiB` 只表示关联图片的估算值。`--suggest` 只读，最多列出 40 条候选和完整匹配数量。它不创建清单，也不复述原始日志。`no-matches` 表示日志条件满足但未选出图片。`pack-marker`、`no-resource-log` 和 `no-closed-combat` 分别表示包记录不唯一或缺失、缺少资源明细、没有可配对的完整胜利记录。

## 怎么确认它真的工作了

启用支持此功能的 Smoother 版本和原模组，保持「提前加载战斗资源」开启。完整重启游戏，开一局目标角色的单人游戏。在 `godot.log` 搜索 `TextureSheet mod=你的模组ID`，不需要开启详细诊断。

| 日志字段 | 含义 |
|---|---|
| active | 是否匹配这局的角色 |
| valid | 匹配角色且通过包内检查的候选数量 |
| held | 本次由简易清单新准备的图片数。首战结束或离开本局时放开额外引用 |
| joined | 游戏已有这个路径，或同路径请求已经提交、持有。只要同名还不算 |
| managed | 作者已经声明自行管理，该路径让给原作者 |
| cached | 已有缓存，简易清单跳过 |
| busy / budget | 其他加载正在进行，或剩余时间、数量、内存不足 |
| duplicate / invalid / failed | 清单重复、内容无效、加载或读取失败。可用检查工具复核 |

`held=0` 也可能是资源已有安排。`joined` 不保证访问或帧率收益。缺少整行时先看版本、文件位置、文件名、是否启用对应模组和预载开关。检查过程中不需要关闭、移除或绕过已有预热。

只支持主 PCK 内已导入为 CompressedTexture2D 的小型 PNG、JPG、JPEG、WebP。单张估算最多 4 MiB，长宽各不超过 2048，每份 4 KiB 文本最多 8 个不同的路径，整局简易清单总额度 8 张、估算 8 MiB。多个作者共享剩余额度。使用已打包的 Godot 4 标准 PCK v2/v3，不能处理加密包、外置大图、附加 PCK 或脚本。估算无法精确反映显存占用，清单也不能保证帧率提升。

## English

Most mods need no integration. Try one hint only if you can reproduce a hitch from an owned texture that existing loaders miss. Keep it only if it reduces slow frames under the same conditions.

Open **Smoother.html** locally, choose your mod’s main PCK and select a few small combat textures. Put only **smoother.txt** next to your existing mod manifest. No DLL reference, dependency, repack or registration call is needed. Never put this helper or the Node script inside your mod.

Use one imported image path per line. The default targets characters defined in this mod. For a skin or asset-only pack put `@SILENT`, `@FOOL` or the exact character entry on the first non-comment line. Paths are verified against your own main pack. Keep your original logic. Hints use spare capacity and release their extra references after the first combat. Inspect `TextureSheet mod=<id>` in `godot.log` after starting a solo run. Requires Smoother StS2 1.1.0 or later.

`held` is a new temporary reference. `joined` means that the game had the path queued or that another request was actually submitted or held. `managed` identifies an author-owned resource. Check `cached`, `busy`, `budget` and `failed` separately. Keep the original preload logic intact.

### Optional evidence

Drop one matching report or log with the main PCK. The filter is local and read-only. Suggestions never select resources or change a character automatically.

**Small report.** On Smoother StS2 1.1.0 or later, enable combat asset preload and troubleshooting logs, restart, finish two solo battles and return to the menu. Check the timestamp and character of `smoother-first-use-v1.json` in this profile’s `mod_data/sts2perfcompatfix-…/data` folder. The latest successful report can be replaced by another session. Save it outside your mod folder and turn diagnostics off before benchmarking. It holds up to 32 observations or 64 KiB. An asset absent at the opening check was seen in the cache later. Short-lived resources may be missed. These observations do not identify a loader or measure cost. Pass the report directly to `--suggest` or `--parents`.

**Detailed game log.** Drop a single complete UTF-8 `godot.log` (up to 32 MiB) with your main PCK, or use `node check-smoother.cjs "<manifest.json>" --suggest "<godot.log>"`. For this check only, run one isolated solo session with `--verbose`, win a battle, then quit. Remove the flag before performance tests. No file is uploaded, modified or created by the filter.

The filter expects a single matching main pack filename and a matched victory with one observed player. It lists eligible images whose first logged load attempt occurs within 64 lines after a card play, including the first matching line and number of battles. An observed character is a hint only. Check for asset overrides and existing preload logic. A log record cannot establish a successful draw or frame time savings.

**Optional dependency review** — With a matching log, open the advanced section or run `node check-smoother.cjs "<manifest.json>" --parents "<godot.log>"`. It checks bounded metadata for selected local Spine data resources and text scenes with image references. The tool follows up to two levels of local text references. Static links and cache observations are distinct from matching lines in a verbose log. A scene that references at least two reported images may appear separately in the possibleScenes list. Its own use was not observed. Multiple scenes can share those images. Check the original resources, scripts, dependencies and existing warmup logic in your own project. Never add scenes or skeleton files to `smoother.txt`. Reported image sizes exclude all other dependencies and runtime allocations.

**Existing object cache.** If your own factory already shares a reusable object, see [OwnerCache.md](OwnerCache.md) for a separate, optional source integration. Compile the adapter into your own assembly. Keep lazy loading intact. Do not copy the sample source into the game folder.
