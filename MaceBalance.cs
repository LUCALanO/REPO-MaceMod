using System;

namespace Mace;

/// <summary>
/// 钉头锤的纯函数平衡计算。无状态、无 Unity 依赖，方便行为脚本/补丁在任何时机调用。
///
/// 伤害曲线（height 为落点高度，单位米）：
///   height &lt;= deadHeight            → baseDamage
///   deadHeight &lt; height &lt;= 拐点高度 → baseDamage + damagePerMeter * (height - deadHeight)
///   height &gt; 拐点高度               → kneeDamage + damagePerMeter * postKneeSlopeScale * (height - 拐点高度)
///   其中 拐点高度 = deadHeight + (kneeDamage - baseDamage) / damagePerMeter
///
/// 【安全回退】配置非法（null / NaN / Infinity / 斜率 &lt;= 0 / kneeDamage &lt;= baseDamage）时
/// 退化为恒定 baseDamage，保证不抛异常、不发生除零；正常配置下**不钳制高度、不设伤害上限**。
/// </summary>
public static class MaceBalance
{
    /// <summary>
    /// 按落点高度计算伤害（基础伤害取 <c>settings.baseDamage</c>）。保留旧签名以兼容既有调用。
    /// </summary>
    public static int ComputeDamage(float height, MaceSettings settings)
    {
        if (settings == null) return 0;
        return ComputeDamage(height, settings, settings.baseDamage);
    }

    /// <summary>
    /// 按落点高度计算伤害，基础伤害由调用方显式传入（用于配置覆盖后的有效基础伤害）。
    /// 结果四舍五入到整数；仅做 int 溢出保护，不做游戏性上限。
    /// 曲线仍只按 deadHeight / kneeDamage / damagePerMeter 的形状计算，仅基础数值来源不同。
    /// </summary>
    public static int ComputeDamage(float height, MaceSettings settings, int baseDamage)
    {
        // 未接线（prefab 上没拖 Settings）时返回 0：宁可打不出伤害，也不要空引用崩溃。
        if (settings == null) return 0;

        float deadHeight = settings.deadHeight;
        float damagePerMeter = settings.damagePerMeter;
        int kneeDamage = settings.kneeDamage;
        float postKneeSlopeScale = settings.postKneeSlopeScale;

        // 配置里任何一项非有限值（NaN / ±Infinity）都按非法配置处理。
        if (!IsFinite(height) || !IsFinite(deadHeight) || !IsFinite(damagePerMeter)
            || !IsFinite(postKneeSlopeScale))
        {
            return baseDamage;
        }

        // 拐点高度要除以 damagePerMeter：斜率非正时无法定义拐点，直接退化为基础伤害。
        // kneeDamage <= baseDamage 则曲线没有上升段，同样视为非法配置。
        if (damagePerMeter <= 0f || kneeDamage <= baseDamage)
            return baseDamage;

        // 低于死亡高度（含负数高度）：恒定基础伤害，不钳制 height 本身。
        if (height <= deadHeight)
            return baseDamage;

        // 用 double 做差值，避免异常配置下 int 相减溢出（正常数值不受影响）。
        float kneeHeight = deadHeight
            + (float)(((double)kneeDamage - baseDamage) / damagePerMeter);

        double damage;
        if (height <= kneeHeight)
        {
            damage = baseDamage + (double)damagePerMeter * (height - deadHeight);
        }
        else
        {
            // 拐点后斜率收窄；postKneeSlopeScale 为负数时按 0 处理（伤害停在 kneeDamage），
            // 避免出现“越高伤害越低”的负增长曲线。
            float scale = postKneeSlopeScale > 0f ? postKneeSlopeScale : 0f;
            damage = kneeDamage + (double)damagePerMeter * scale * (height - kneeHeight);
        }

        return RoundToInt(damage);
    }

    /// <summary>是否为特殊（重击）伤害：严格高于基础伤害即为特殊（基础伤害取 <c>settings.baseDamage</c>，保留旧签名）。</summary>
    public static bool IsSpecial(int damage, MaceSettings settings)
    {
        return settings != null && damage > settings.baseDamage;
    }

    /// <summary>是否为特殊（重击）伤害：使用调用方传入的有效基础伤害（配置覆盖时即配置值）。</summary>
    public static bool IsSpecial(int damage, MaceSettings settings, int baseDamage)
    {
        return settings != null && damage > baseDamage;
    }

    /// <summary>本次伤害消耗的充能格数：超过阈值按重击计费，否则按普通攻击计费。</summary>
    public static int CostBars(int damage, MaceSettings settings)
    {
        if (settings == null) return 0;
        return damage > settings.heavyCostDamageThreshold
            ? settings.heavyCostBars
            : settings.normalCostBars;
    }

    private static bool IsFinite(float value)
    {
        return !float.IsNaN(value) && !float.IsInfinity(value);
    }

    /// <summary>四舍五入（远离零），并做 int 溢出保护。</summary>
    private static int RoundToInt(double value)
    {
        if (double.IsNaN(value)) return 0;
        if (value >= int.MaxValue) return int.MaxValue;
        if (value <= int.MinValue) return int.MinValue;
        return (int)Math.Round(value, MidpointRounding.AwayFromZero);
    }
}
