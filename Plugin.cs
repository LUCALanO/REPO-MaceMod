using System;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;

namespace Mace;

/// <summary>
/// BepInEx 入口。只负责：日志、REPOLib 硬依赖、Harmony 初始化、按类隔离注册补丁，
/// 以及玩家可配置项（基础伤害 / 高伤害多倍扣电 / 详细命中日志）。
///
/// 刻意不做的事：
///   - 不注册 ItemContent —— 钉头锤的资产由内容工程 bundle 自动注册；
///   - 不写任何 <see cref="MaceSettings"/> 字段，也不改写 ScriptableObject 资产；
///     仅在配置未初始化时把 <c>settings.baseDamage</c> 作为基础伤害回退值读取；
///   - 不用 <c>Harmony.PatchAll()</c> 全程序集注册，避免一条补丁失配连带跳过其它补丁类。
/// </summary>
[BepInPlugin(Guid, "Mace", "0.1.0")]
[BepInDependency("REPOLib", BepInDependency.DependencyFlags.HardDependency)]
[BepInProcess("REPO.exe")]
public sealed class Plugin : BaseUnityPlugin
{
    public const string Guid = "Luca.Mace";

    /// <summary>全局日志源，供 MaceBehaviour / 各补丁类使用（<c>Plugin.Log</c>）。</summary>
    internal static ManualLogSource Log;

    /// <summary>
    /// 基础伤害（BepInEx 配置，section General）。未执行 Awake / 未绑定时为 null；
    /// 运行期请统一走 <see cref="ResolveBaseDamage"/>，不要直接拿它当唯一来源。
    /// </summary>
    internal static ConfigEntry<int> BaseDamage;

    /// <summary>
    /// 是否启用高伤害多倍扣电（BepInEx 配置，section General）。
    /// false 时无论伤害多少都只扣 <c>settings.normalCostBars</c>。
    /// 未初始化（null）时按 true 回退。
    /// </summary>
    internal static ConfigEntry<bool> EnableHeavyCost;

    /// <summary>
    /// 详细命中诊断开关（BepInEx 配置，section Diagnostics）。未初始化时为 null，
    /// <see cref="DetailedHitLoggingEnabled"/> 已做 null 保护，任何时机读取都不会 NRE。
    /// </summary>
    internal static ConfigEntry<bool> DetailedHitLogging;

    /// <summary>基础伤害允许的最小值（运行时对配置值夹取）。</summary>
    internal const int BaseDamageMin = 50;

    /// <summary>基础伤害允许的最大值（运行时对配置值夹取）。</summary>
    internal const int BaseDamageMax = 150;

    /// <summary>
    /// 把基础伤害夹取到 [<see cref="BaseDamageMin"/>, <see cref="BaseDamageMax"/>]。
    /// 用 System.Math 而非 Mathf，避免插件层引入 Unity 依赖。
    /// </summary>
    internal static int ClampBaseDamage(int value)
    {
        return Math.Max(BaseDamageMin, Math.Min(BaseDamageMax, value));
    }

    /// <summary>
    /// 运行时有效基础伤害：优先配置值（并夹取到 50~150）；配置未初始化时回退 <c>settings.baseDamage</c>。
    /// 绝不在 Plugin 层把 100 当作唯一回退（未接 Settings 时返回 0，调用方另有保护）。
    /// </summary>
    internal static int ResolveBaseDamage(MaceSettings settings)
    {
        if (BaseDamage != null)
            return ClampBaseDamage(BaseDamage.Value);

        return settings != null ? settings.baseDamage : 0;
    }

    /// <summary>高伤害多倍扣电开关；配置未初始化（null）时按 true 回退。</summary>
    internal static bool HeavyCostEnabled
    {
        get { return EnableHeavyCost == null || EnableHeavyCost.Value; }
    }

    /// <summary>
    /// 是否输出 <c>[MaceHit]</c> 结构化详细命中日志。默认关闭；配置未初始化时同样为 false。
    /// 诊断异常绝不能影响命中，因此这里只做只读安全判断。
    /// </summary>
    internal static bool DetailedHitLoggingEnabled
    {
        get { return DetailedHitLogging != null && DetailedHitLogging.Value; }
    }

    /// <summary>
    /// 需要注册的补丁类（完整类型名）。用字符串查找而不是直接 typeof：
    /// 对应源文件由其它人维护，即使暂时缺失也只降级该条并在日志里报告，不会让整个插件加载失败。
    /// 命名空间统一为 Mace。
    /// </summary>
    private static readonly string[] PatchTypeNames =
    {
        "Mace.MaceEnemyHurtPatch",
        "Mace.MeleeStatePatch",
    };

    private Harmony _harmony;

    private void Awake()
    {
        Log = Logger;

        // 基础伤害：配置值覆盖曲线基准；未绑定时才回退 assets 里的 settings.baseDamage。
        // 只影响运行时有效值，不改写 prefab / ScriptableObject 资产。
        BaseDamage = Config.Bind(
            "General",
            "BaseDamage",
            100,
            new ConfigDescription(
                "基础伤害（落点高度不超过 deadHeight 时的伤害，也是判定“特殊/重击”的基准），"
                + "有效范围 50~150，运行时对配置值夹取，越界按边界值生效（默认 100）。"
                + "只影响运行时有效值，不会改写 prefab 资产里的 MaceSettings.baseDamage。",
                new AcceptableValueRange<int>(BaseDamageMin, BaseDamageMax)));

        // 高伤害多倍扣电：关闭后伤害再高也只扣 normalCostBars。
        EnableHeavyCost = Config.Bind(
            "General",
            "EnableHeavyCost",
            true,
            "是否启用高伤害多倍扣电：伤害超过 heavyCostDamageThreshold 时按 heavyCostBars 扣电。"
            + "关闭后无论伤害多少都只扣 normalCostBars。");

        // 详细命中诊断：默认关闭；开启后每次成功命中额外输出一条 [MaceHit] 详细日志。
        DetailedHitLogging = Config.Bind(
            "Diagnostics",
            "EnableDetailedHitLogging",
            false,
            "是否输出 [MaceHit] 结构化详细命中日志（理论伤害、实际扣血、各阈值拐点、扣电前后电量）。"
            + "默认关闭；开启后每次成功命中额外输出一条详细日志。");

        // 日志显示最终生效值（已夹取 50~150），并附配置原始值，便于发现 cfg 越界。
        int configuredBaseDamage = BaseDamage.Value;
        int effectiveBaseDamage = ClampBaseDamage(configuredBaseDamage);

        string configPath = Config != null ? Config.ConfigFilePath : "<unknown>";
        Log.LogInfo(
            "[Mace] 配置加载完成：配置文件=" + configPath
            + " BaseDamage=" + effectiveBaseDamage
            + "（生效值，配置原始值=" + configuredBaseDamage + "）"
            + " EnableHeavyCost=" + EnableHeavyCost.Value
            + " EnableDetailedHitLogging=" + DetailedHitLogging.Value);

        _harmony = new Harmony(Guid);

        PatchAllIsolated();

        Log.LogInfo("Mace plugin loaded.");
    }

    /// <summary>
    /// **逐类 try/catch 注册补丁**：
    ///   1) 类型查找失败 / 找不到 → 只跳过这一条；
    ///   2) 注册抛异常 → 只降级这一条；
    ///   另一个补丁类照常生效，插件本身不因补丁失配而加载失败。
    ///
    /// 【为什么用 CreateClassProcessor(type).Patch()】它与 Harmony 的 PatchAll(type) 等价，
    /// 都只处理传入类型上的 [HarmonyPatch]；且已在本仓库其它插件里验证可用。
    /// </summary>
    private void PatchAllIsolated()
    {
        int failed = 0;

        for (int i = 0; i < PatchTypeNames.Length; i++)
        {
            string fullName = PatchTypeNames[i];
            Type patchType;

            try
            {
                patchType = AccessTools.TypeByName(fullName);
            }
            catch (Exception e)
            {
                failed++;
                Log.LogError($"[Mace] 查找补丁类 `{fullName}` 失败（只跳过这一条）：{e.Message}");
                continue;
            }

            if (patchType == null)
            {
                failed++;
                Log.LogWarning($"[Mace] 未找到补丁类 `{fullName}`（对应源文件可能尚未加入工程），已跳过。");
                continue;
            }

            try
            {
                _harmony.CreateClassProcessor(patchType).Patch();
                Log.LogInfo($"[Mace] 已注册补丁类 `{patchType.FullName}`。");
            }
            catch (Exception e)
            {
                failed++;
                // 只报错、不抛出：一条补丁失配不该拖垮另一条补丁，更不该让整个插件加载失败。
                Log.LogError($"[Mace] 补丁类 `{patchType.FullName}` 注册失败（只降级这一条）：{e}");
            }
        }

        if (failed > 0)
            Log.LogWarning($"[Mace] 有 {failed} 个补丁类未注册成功，其余补丁照常生效。");
    }

    /// <summary>插件卸载 / 游戏退出：解掉自己的补丁，不给下一次热重载留失效实例。</summary>
    private void OnDestroy()
    {
        _harmony?.UnpatchSelf();
    }
}
