using System;

namespace Mace;

/// <summary>
/// 钉头锤的纯函数平衡计算。无状态、无 Unity 依赖，方便行为脚本/补丁在任何时机调用。
///
/// 伤害曲线（height 为落点高度，单位米）：
///   height &lt;= deadHeight                       → baseDamage
///   deadHeight &lt; height &lt;= 第一拐点高度        → baseDamage + damagePerMeter * (height - deadHeight)
///   第一拐点高度 &lt; height &lt;= 第二拐点高度      → kneeDamage + 第一拐点后斜率 * (height - 第一拐点高度)
///   height &gt; 第二拐点高度                      → secondKneeDamage + 第二拐点后斜率 * (height - 第二拐点高度)
///   其中：
///     第一拐点高度   = deadHeight + (kneeDamage - baseDamage) / damagePerMeter
///     第一拐点后斜率 = damagePerMeter * postKneeSlopeScale
///     第二拐点高度   = 第一拐点高度 + (secondKneeDamage - kneeDamage) / 第一拐点后斜率
///     第二拐点后斜率 = 第一拐点后斜率 * secondKneeSlopeScale
///   第二拐点高度由“伤害值”反推，配置的是伤害不是高度；各段在拐点处连续，无跳变。
///
/// 【安全回退】配置非法（null / NaN / Infinity / 斜率 &lt;= 0 / kneeDamage &lt;= baseDamage）时
/// 退化为恒定 baseDamage，保证不抛异常、不发生除零；正常配置下**不钳制高度、不设伤害上限**。
/// 第二拐点非法（secondKneeDamage &lt;= kneeDamage、第一拐点后斜率 &lt;= 0、secondKneeSlopeScale
/// 为负 / NaN / Infinity）时**退化为原来的单拐点曲线**，不会产生 NaN 高度或伤害。
/// 旧 Settings 资产缺少第二拐点字段时反序列化为 0/0，这里回退代码默认 500 / 0.5。
/// </summary>
public static class MaceBalance
{
    /// <summary>第二拐点伤害的代码默认值（旧资产字段缺失回退用）。</summary>
    internal const float DefaultSecondKneeDamage = 500f;

    /// <summary>第二拐点后斜率比例的代码默认值（旧资产字段缺失回退用）。</summary>
    internal const float DefaultSecondKneeSlopeScale = 0.5f;

    /// <summary>
    /// 解析第二拐点配置，处理旧资产兼容。
    ///
    /// 旧资产中两个新字段都不存在，Unity 反序列化后读到 0/0；只有“同时为 0”才视为旧资产，
    /// 回退 500 / 0.5（不意外禁用第二拐点）。0 斜率本身是合法配置（表示越过第二拐点后不再增长），
    /// 所以不能用“斜率为 0”单独判断旧资产。
    /// 其余值原样返回：NaN / Infinity / 负斜率等非法值由 <see cref="ComputeDamage(float, MaceSettings, int)"/>
    /// 统一判定并安全退化为单拐点曲线。
    /// </summary>
    internal static void ResolveSecondKnee(
        float rawSecondKneeDamage,
        float rawSecondKneeSlopeScale,
        out float secondKneeDamage,
        out float secondKneeSlopeScale)
    {
        if (rawSecondKneeDamage == 0f && rawSecondKneeSlopeScale == 0f)
        {
            secondKneeDamage = DefaultSecondKneeDamage;
            secondKneeSlopeScale = DefaultSecondKneeSlopeScale;
            return;
        }

        secondKneeDamage = rawSecondKneeDamage;
        secondKneeSlopeScale = rawSecondKneeSlopeScale;
    }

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
    /// 曲线形状由 deadHeight / kneeDamage / damagePerMeter / postKneeSlopeScale 与
    /// secondKneeDamage / secondKneeSlopeScale 决定，仅基础数值来源不同。
    /// </summary>
    public static int ComputeDamage(float height, MaceSettings settings, int baseDamage)
    {
        // 未接线（prefab 上没拖 Settings）时返回 0：宁可打不出伤害，也不要空引用崩溃。
        if (settings == null) return 0;

        float deadHeight = settings.deadHeight;
        float damagePerMeter = settings.damagePerMeter;
        int kneeDamage = settings.kneeDamage;
        float postKneeSlopeScale = settings.postKneeSlopeScale;

        // 旧资产（两个新字段反序列化为 0/0）回退 500/0.5；NaN/Infinity/负值等留在下方统一判非法。
        ResolveSecondKnee(
            settings.secondKneeDamage,
            settings.secondKneeSlopeScale,
            out float secondKneeDamage,
            out float secondKneeSlopeScale);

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

        // 第一拐点前：与旧曲线完全一致。
        if (height <= kneeHeight)
        {
            double damage = baseDamage + (double)damagePerMeter * (height - deadHeight);
            return RoundToInt(damage);
        }

        // 第一拐点后斜率收窄；postKneeSlopeScale 为负数时按 0 处理（伤害停在 kneeDamage），
        // 避免出现“越高伤害越低”的负增长曲线。
        float scale = postKneeSlopeScale > 0f ? postKneeSlopeScale : 0f;
        double firstPostSlope = (double)damagePerMeter * scale;

        // 第二拐点仅在斜率可反推、伤害递增、斜率比例非负且有限时启用；
        // 任一条件不满足就沿用原单拐点曲线（安全退化，绝不产生 NaN/跳变）。
        bool secondKneeEnabled = firstPostSlope > 0d
            && IsFinite(secondKneeDamage)
            && secondKneeDamage > kneeDamage
            && IsFinite(secondKneeSlopeScale)
            && secondKneeSlopeScale >= 0f;

        // 第二拐点由伤害值反推高度；用 double 计算，避免 float 溢出成 Infinity。
        // 第二拐点斜率为 0 时该段平坦：越过第二拐点后伤害不再增长。
        double secondKneeHeight = secondKneeEnabled
            ? kneeHeight + ((double)secondKneeDamage - kneeDamage) / firstPostSlope
            : double.NaN;
        double secondPostSlope = secondKneeEnabled
            ? firstPostSlope * secondKneeSlopeScale
            : 0d;

        double result;
        if (!secondKneeEnabled || height <= secondKneeHeight)
        {
            // 单拐点退化分支与旧表达式顺序完全相同，保证既有数值不变。
            result = kneeDamage + firstPostSlope * (height - kneeHeight);
        }
        else
        {
            // 在 height == secondKneeHeight 处两段都等于 secondKneeDamage，连续无跳变。
            result = secondKneeDamage + secondPostSlope * (height - secondKneeHeight);
        }

        return RoundToInt(result);
    }

    /// <summary>
    /// 计算用于诊断/简要日志的拐点信息，公式与 <see cref="ComputeDamage(float, MaceSettings, int)"/> 同源。
    ///
    /// 返回 false 表示曲线没有可用的第一拐点（此时各 out 均为 NaN）。
    /// <paramref name="secondKneeHeight"/> / <paramref name="secondKneeSlope"/> 为 NaN 表示第二拐点未启用
    /// （配置非法，已退化为单拐点）。<paramref name="secondKneeDamage"/> / <paramref name="secondKneeSlopeScale"/>
    /// 是经旧资产兼容后的配置值（非法值保持原样，便于诊断看清问题）。
    /// </summary>
    internal static bool TryComputeKneeInfo(
        MaceSettings settings,
        int baseDamage,
        out float kneeHeight,
        out float postKneeSlope,
        out float secondKneeDamage,
        out float secondKneeSlopeScale,
        out float secondKneeHeight,
        out float secondKneeSlope)
    {
        kneeHeight = float.NaN;
        postKneeSlope = float.NaN;
        secondKneeDamage = float.NaN;
        secondKneeSlopeScale = float.NaN;
        secondKneeHeight = float.NaN;
        secondKneeSlope = float.NaN;

        if (settings == null)
            return false;

        float deadHeight = settings.deadHeight;
        float damagePerMeter = settings.damagePerMeter;
        int kneeDamage = settings.kneeDamage;
        float postKneeSlopeScale = settings.postKneeSlopeScale;

        ResolveSecondKnee(
            settings.secondKneeDamage,
            settings.secondKneeSlopeScale,
            out secondKneeDamage,
            out secondKneeSlopeScale);

        if (!IsFinite(deadHeight) || !IsFinite(damagePerMeter) || !IsFinite(postKneeSlopeScale))
            return false;
        if (damagePerMeter <= 0f || kneeDamage <= baseDamage)
            return false;

        kneeHeight = deadHeight
            + (float)(((double)kneeDamage - baseDamage) / damagePerMeter);

        float scale = postKneeSlopeScale > 0f ? postKneeSlopeScale : 0f;
        // 与 ComputeDamage 相同的 double 计算顺序，避免诊断值因 float 先行舍入而漂移。
        double firstPostSlope = (double)damagePerMeter * scale;
        postKneeSlope = (float)firstPostSlope;

        if (firstPostSlope > 0d
            && IsFinite(secondKneeDamage)
            && secondKneeDamage > kneeDamage
            && IsFinite(secondKneeSlopeScale)
            && secondKneeSlopeScale >= 0f)
        {
            // 极端配置下转 float 可能溢出为 Infinity；诊断侧按 N/A 展示，不影响结算。
            secondKneeHeight = (float)(kneeHeight
                + ((double)secondKneeDamage - kneeDamage) / firstPostSlope);
            secondKneeSlope = (float)(firstPostSlope * secondKneeSlopeScale);
        }

        return true;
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
