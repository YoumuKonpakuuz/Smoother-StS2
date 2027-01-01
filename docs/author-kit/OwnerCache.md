# 复用作者已有的资源缓存

这个入口给已经有共享资源缓存的 C# 模组使用。普通贴图继续用 [smoother.txt](README.md)。没有编译依赖、启动顺序要求或玩家新开关。需要 Smoother StS2 1.1.0 或更新版本。

## 最小接入

把同目录的 `OwnerCacheV1.cs.txt` 复制到自己的**源码项目**，另存为 `OwnerCacheV1.cs`。程序集里只保留一份。修改两个常量和 `Prepare` 的内容。

```csharp
namespace SmootherIntegration {
    internal static class OwnerCacheV1 {
        public const string Characters = "@self";
        public const int KiBPerEntry = 1024;

        public static Godot.Resource Prepare(string hero, int index) {
            if (index == 0) return HitEffect.GetSharedShader();
            return null;
        }
    }
}
```

`HitEffect.GetSharedShader()` 是示意。替换成你项目里**实际播放时也会调用的同一个缓存入口**。如果手头只有一堆图片，或者每次播放都创建独立材质，就不适合用这个入口。模板默认返回空值。开启可空引用检查的项目可以把返回类型写成 `Godot.Resource?`。

- `@self` 匹配当前角色的程序集属于本模组的情况。皮肤、前置和共享资源包写实际的角色 ID，比如 `SILENT` 或 `SILENT,DEFECT`。不填通配符或空格，区分大小写。其余角色不会调用。
- `KiBPerEntry` 写每次取回一个对象的保守估算，考虑贴图和依赖。范围 1 至 8192 KiB，每项最低按 512 KiB 计。不同资源差距大时选上限。不要把整套资产藏在一个槽位里。
- 首战准备时从 0 顺序调用。让最常用的对象排在最前面。返回空值会结束本来源。最多检查四个来源，按轮次交替，每个来源最多六个槽位。只在原有计划还有余量时使用，合计最多八项、估算 8 MiB，整个准备阶段有 8 毫秒的软预算。已经开始的回调无法强行中止。任何一次都可能因额度、时机、关闭优化或缺少 Smoother 而完全跳过。
- 程序集必须是已加载、非动态、不可卸载的正式模组程序集。使用固定命名空间、类名、两个公开常量和公开静态方法。不能把类名或函数名放进 JSON、TXT 或日志里触发执行。

## 复用与兼容

1. 只返回自己已建立的、后续仍会由原模组使用的有效共享资源。可用已缓存的着色器。按场景独占的资源、脚本、正在播放的节点或承载角色状态的对象不适合复用。
2. 缓存的建立、更新、失效和清理仍由作者负责。Smoother 不持有返回对象，不复制或销毁对象，不代为创建场景、改材质参数、强制绘制或跨线程调引擎 API。已有对象池继续遵循原来的生命周期。
3. 回调运行在游戏主线程。避免阻塞 I/O、等待任务、改变牌局或随机数、依赖下一帧才能完成的工作。方法被调用不保证实际绘制已经完成。只有纯贴图需要声明时用普通清单。对已有自管预热不要重复接入。
4. 返回无效对象或抛异常会停止这个来源，其他来源仍有机会使用剩余预算。返回同一个对象两次时停止继续遍历该来源。已经发生的副作用无法撤销。实际演出保持正常取用，禁止把准备成功当作前置条件。
5. 建议至少验证未安装 Smoother、关闭提前加载、正常启用三种情况。对照准备前与真正使用时的 `GetInstanceId()`，记录实际创建次数，并检查换角色、返回菜单和再次开局。查看 `godot.log` 的 `OwnerCache` 行。`ready` 是实际收到的不同有效对象数。它不能证明每个对象后来都上屏，也不能代替延迟测试。

## English

Use only with an existing owner-managed shared cache. Copy `OwnerCacheV1.cs.txt` into your mod's source project and rename it to `OwnerCacheV1.cs`. Implement the sample with the same getter the effect uses at playback. Keep normal on-demand creation and invalidation. Specify the character ID or a comma-separated list for a skin or shared library. Use `@self` only if this mod defines the character. Set a realistic upper estimate per entry, including dependencies. Return null when done.

The hook may be skipped. It runs on the main thread during first combat setup, with a shared soft budget of 8 ms. Only unused plan capacity is available. It processes at most four providers, six calls per provider, eight entries overall, estimated 8 MiB maximum. An exception, invalid result or repeated object stops that provider. Return a valid shared resource owned by the mod, with an empty in-memory path or a path under its own resource root. Avoid blocking, finalizing a resource, modifying game state or replacing a per-instance object. Smoother does not retain or dispose it. Check identity in your own ordinary getter after preparation. This interface is optional and has no binary dependency on Smoother.
