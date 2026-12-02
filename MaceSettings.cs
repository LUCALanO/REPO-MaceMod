using UnityEngine;

namespace Mace;

/// <summary>
/// 钉头锤的平衡参数。
///
/// 【数据来源】独立 ScriptableObject 资产：Unity 里 <c>Create &gt; Mace &gt; Mace Settings</c> 创建，
/// 填值后拖到 <see cref="MaceBehaviour.settings"/>（Inspector 字段名 Settings）上。
/// **不使用 BepInEx ConfigEntry，运行时只读不改写** —— 联机两端读的是同一份资产数值。
///
/// 【为什么是 ScriptableObject 资产，而不是嵌套 [Serializable] class】
/// 嵌套在 prefab 上的普通 [Serializable] 对象在 bundle 实例化链路中曾出现字段未应用、
/// 运行时全部回退到字段默认值的情况（例如 heavyCostDamageThreshold 实际 250 却读到 200）。
/// 独立资产引用让 Unity 按资产 GUID 反序列化，避免整块内嵌数据回退默认。
///
/// Unity 只序列化 public 字段 / [SerializeField] 字段；这里刻意不用属性，避免 Inspector 里看不到、改不了。
/// </summary>
[CreateAssetMenu(fileName = "MaceSettings", menuName = "Mace/Mace Settings")]
public class MaceSettings : ScriptableObject
{
    [Header("伤害与高度曲线")]
    [Tooltip("高度不超过 deadHeight 时的固定伤害。")]
    public int baseDamage = 100;

    [Tooltip("开始按高度增伤的基准高度（米）。默认 2.5m，让普通单跳保持基础伤害。")]
    public float deadHeight = 2.5f;

    [Tooltip("拐点前每高出 1 米增加的伤害；默认 75，与基础100、四跳约6.67m=400配套。")]
    public float damagePerMeter = 75f;

    [Tooltip("曲线拐点处的伤害。超过拐点后斜率按 postKneeSlopeScale 收窄。")]
    public int kneeDamage = 350;

    [Tooltip("拐点后斜率比例。默认 0.8：拐点前75/m、之后60/m，约5.83m=350、6.67m=400。")]
    [Range(0f, 1f)]
    public float postKneeSlopeScale = 0.8f;

    [Header("第二伤害拐点")]
    [Tooltip("第二拐点处的伤害值（不是高度）。超过该伤害后斜率按 secondKneeSlopeScale 再次收窄。默认 500。"
        + "旧资产缺少字段（两项均读到 0）时回退代码默认 500/0.5，不会意外禁用第二拐点。")]
    public float secondKneeDamage = 500f;

    [Tooltip("第二拐点后斜率相对“第一拐点后斜率”的比例。默认 0.5（57/m × 0.5 = 28.5/m）；"
        + "0 表示 500 伤害后不再增长。")]
    [Range(0f, 1f)]
    public float secondKneeSlopeScale = 0.5f;

    [Header("充能消耗")]
    [Tooltip("伤害超过该值时按重击计费，否则按普通攻击计费。")]
    public int heavyCostDamageThreshold = 200;

    [Tooltip("普通攻击消耗的充能格数。")]
    public int normalCostBars = 1;

    [Tooltip("重击消耗的充能格数。")]
    public int heavyCostBars = 2;

    [Header("主目标命中")]
    [Tooltip("主目标被命中的眩晕时长（秒）。")]
    public float primaryStunTime = 5f;

    [Tooltip("主目标命中时的击退力度。")]
    public float primaryHitForce = 30f;

    [Tooltip("主目标命中时的扭矩。")]
    public float primaryHitTorque = 15f;

    [Header("范围冲击")]
    [Tooltip("范围冲击半径（米）。")]
    public float aoeRadius = 6f;

    [Tooltip("范围冲击造成的眩晕时长（秒）。")]
    public float aoeStunTime = 2f;

    [Tooltip("范围冲击的水平/径向力度。")]
    public float aoeHitForce = 25f;

    [Tooltip("范围冲击的向上力度。")]
    public float aoeUpwardForce = 8f;

    [Tooltip("范围冲击的扭矩。")]
    public float aoeHitTorque = 10f;

    [Header("高度上报与延迟")]
    [Tooltip("本地高度上报的最小间隔（秒）。")]
    public float heightReportInterval = 0.1f;

    [Tooltip("落地后保留本次落差的宽限时间；挥击快照会在整个本次 Swinging 期间保留。")]
    public float landingGrace = 0.5f;

    [Tooltip("远端高度数据的最大有效时长（秒），超过视为过期。")]
    public float remoteHeightMaxAge = 0.35f;

    [Tooltip("从玩家位置向下寻找可落脚地面的最大距离（米）；找不到时回退到原版 fallDistance。")]
    public float groundRaycastDistance = 100f;

    [Tooltip("每次挥击首次命中时在 BepInEx 日志记录有效高度与伤害，用于校准四跳高度。")]
    public bool debugHeightLogging = false;

    [Header("空中目标净空")]
    [Tooltip("从目标最低实心碰撞体向下寻找可站立支撑面的最大射线距离（米）；"
        + "非法值（<=0 / NaN / Infinity）或旧资产读到 0 时回退 10 米。")]
    public float targetClearanceRayDistance = 10f;

    [Tooltip("目标净空大于该值（米）时视为空中命中并改播空中音效；"
        + "非法值或旧资产读到 0 时回退 0.5 米。")]
    public float airHitClearanceThreshold = 0.5f;

    [Header("连续挥动会话")]
    [Tooltip("离开 Swinging 后在该窗口（秒）内重新进入视为同一次连续挥动；只有超过窗口才重新计费/锁伤。")]
    public float swingContinuationGrace = 0.3f;

    // 说明：字段名与默认值是与行为脚本/网络协议共享的契约，改动需同步 prefab 与其它脚本。
}
