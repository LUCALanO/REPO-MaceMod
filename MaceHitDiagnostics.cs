using System;
using System.Globalization;
using System.Text;
using HarmonyLib;
using UnityEngine;

namespace Mace;

/// <summary>
/// 详细命中诊断：只负责读取快照、计算派生值、格式化并输出一条 <c>[MaceHit]</c> 日志。
///
/// 【边界】
///   · 纯诊断，绝不写伤害 / 抗性 / 耗电 / 模型 / 粒子 / AOE / 音效字段；
///   · 所有入口都吞掉自身异常（最多警告一次），诊断失败绝不能影响命中；
///   · 不在本文件注册任何 Harmony 补丁，避免误伤其它武器。
///
/// 【0.5 字段依据（REPO_Patcher 导出的 Assembly-CSharp）】
///   · <c>Enemy.HasHealth</c> / <c>Enemy.Health</c>（internal，Publicize 后可读）；
///   · <c>EnemyHealth.healthCurrent</c>（internal，当前生命值，Hurt 中直接扣减）；
///   · <c>EnemyHealth.damageResistance</c>（private，用 <see cref="AccessTools.FieldRefAccess{T,F}(string)"/>
///     读取，避免依赖 private 字段的可见性）；
///   · 实际扣血：<c>EnemyHealth.Hurt</c> 中 <c>healthCurrent -= (int)(damage * (1 - min(resistance, 1)))</c>，
///     死亡时钳到 0，因此用“命中前后 healthCurrent 差”作为实际伤害，不含后续摔伤。
/// </summary>
internal static class MaceHitDiagnostics
{
    /// <summary>单次命中瞬间的 EnemyHealth 快照；<see cref="Valid"/> = false 表示无 Health / 已销毁 / 读取失败。</summary>
    internal readonly struct HealthSnapshot
    {
        public readonly bool Valid;
        public readonly int HealthCurrent;
        public readonly float DamageResistance;

        public HealthSnapshot(bool valid, int healthCurrent, float damageResistance)
        {
            Valid = valid;
            HealthCurrent = healthCurrent;
            DamageResistance = damageResistance;
        }
    }

    // private damageResistance 的读取委托：首次使用时解析，解析失败只警告一次并退化为 N/A。
    private static AccessTools.FieldRef<EnemyHealth, float> _damageResistanceRef;
    private static bool _damageResistanceRefResolved;

    // 诊断自身异常只提示一次，避免逐次命中刷屏。
    private static bool _failureWarned;

    /// <summary>
    /// 读取敌人当前生命与抗性。无 Health / 敌人已销毁 / 任意异常都返回 Invalid，绝不抛出。
    /// </summary>
    internal static HealthSnapshot CaptureHealth(Enemy enemy)
    {
        try
        {
            if (enemy == null)
                return default;

            if (!enemy.HasHealth)
                return default;

            EnemyHealth health = enemy.Health;
            if (health == null)
                return default;

            return new HealthSnapshot(true, health.healthCurrent, ReadDamageResistance(health));
        }
        catch (Exception e)
        {
            WarnFailureOnce(e);
            return default;
        }
    }

    private static float ReadDamageResistance(EnemyHealth health)
    {
        if (!_damageResistanceRefResolved)
        {
            _damageResistanceRef = AccessTools.FieldRefAccess<EnemyHealth, float>("damageResistance");
            _damageResistanceRefResolved = true;
        }

        return _damageResistanceRef(health);
    }

    /// <summary>
    /// 输出本次成功敌人命中的唯一一条结构化日志。异常全部吞掉，绝不影响命中。
    ///
    /// <paramref name="costDamage"/> 为按命中前剩余血量封顶后的计费伤害
    /// （<paramref name="costCapApplied"/> 表示确实发生了封顶）；
    /// 费用阈值 <c>heavyCostDamageThreshold</c> 的比较基于 costDamage，而非名义 damage。
    /// </summary>
    internal static void LogEnemyHit(
        MaceBehaviour behaviour,
        Enemy enemy,
        int damage,
        int costDamage,
        bool costCapApplied,
        bool chargedThisHit,
        int actualCostBars,
        float batteryLifeBefore,
        float batteryLifeAfter,
        int batteryLifeIntBefore,
        int batteryLifeIntAfter,
        HealthSnapshot healthBefore,
        HealthSnapshot healthAfter)
    {
        try
        {
            if (behaviour == null)
                return;

            MaceSettings settings = behaviour.Settings;

            // 配置的资产值仅用于对照；实际结算/特殊判定/拐点都以有效基础伤害为准。
            int configuredBaseDamage = settings != null ? settings.baseDamage : 0;
            int effectiveBaseDamage = behaviour.EffectiveBaseDamage;
            float deadHeight = settings != null ? settings.deadHeight : float.NaN;
            float damagePerMeter = settings != null ? settings.damagePerMeter : float.NaN;
            int kneeDamage = settings != null ? settings.kneeDamage : 0;
            float configuredScale = settings != null ? settings.postKneeSlopeScale : float.NaN;
            float effectiveScale = IsFinite(configuredScale) && configuredScale > 0f ? configuredScale : 0f;
            float postKneeSlope = IsFinite(damagePerMeter)
                ? damagePerMeter * effectiveScale
                : float.NaN;

            // 与 MaceBalance 完全一致的拐点高度；配置非法时为 N/A。
            float kneeHeight = float.NaN;
            if (settings != null && IsFinite(deadHeight) && IsFinite(damagePerMeter)
                && damagePerMeter > 0f && kneeDamage > effectiveBaseDamage)
            {
                kneeHeight = deadHeight
                    + (float)(((double)kneeDamage - effectiveBaseDamage) / damagePerMeter);
            }

            float height = behaviour.LockedHeight;
            PlayerAvatar attacker = behaviour.LockedAttacker;

            // 连续挥动会话：真正新挥击与 0.2s 重入的区分依据。
            float now = Time.time;
            int swingSeq = behaviour.SwingSeq;
            float idleGapBeforeSwing = behaviour.SwingIdleGap;
            bool continuedSwing = behaviour.SwingContinued;

            string pastKnee = IsFinite(kneeHeight) ? B(height > kneeHeight) : "N/A";
            string special = settings != null
                ? B(MaceBalance.IsSpecial(damage, settings, effectiveBaseDamage))
                : "N/A";
            // 费用档位按封顶后的 costDamage 判断（与 MaceBalance.CostBars 口径一致），
            // 而不是名义 damage；pastKnee / special 等仍按名义伤害诊断。
            string pastHeavyCostThreshold = settings != null
                ? B(costDamage > settings.heavyCostDamageThreshold)
                : "N/A";
            string pastHeavySoundThreshold = B(damage >= MaceBehaviour.HeavySmashThreshold);

            string healthText;
            string actualHealthDamage;
            string damageResistance;
            if (healthBefore.Valid && healthAfter.Valid)
            {
                healthText = I(healthBefore.HealthCurrent) + "->" + I(healthAfter.HealthCurrent);
                actualHealthDamage = I(healthBefore.HealthCurrent - healthAfter.HealthCurrent);
                damageResistance = F2(healthBefore.DamageResistance);
            }
            else
            {
                healthText = healthBefore.Valid
                    ? I(healthBefore.HealthCurrent) + "->N/A"
                    : (healthAfter.Valid ? "N/A->" + I(healthAfter.HealthCurrent) : "N/A");
                actualHealthDamage = "N/A";

                if (healthBefore.Valid)
                    damageResistance = F2(healthBefore.DamageResistance);
                else if (healthAfter.Valid)
                    damageResistance = F2(healthAfter.DamageResistance);
                else
                    damageResistance = "N/A";
            }

            string remainingHealthBefore = healthBefore.Valid
                ? I(healthBefore.HealthCurrent)
                : "N/A";

            StringBuilder sb = new StringBuilder(384);
            sb.Append("[MaceHit] 命中 enemy=").Append(enemy != null ? enemy.name : "<N/A>")
                .Append(" 主机=").Append(B(SemiFunc.IsMasterClientOrSingleplayer()))
                .Append(" 攻击者=").Append(attacker != null ? attacker.name : "<无>")
                .Append(" | height=").Append(F2(height))
                .Append(" effectiveBaseDamage=").Append(I(effectiveBaseDamage))
                .Append(" baseDamage(settings)=").Append(I(configuredBaseDamage))
                .Append(" deadHeight=").Append(F2(deadHeight))
                .Append(" damagePerMeter=").Append(F2(damagePerMeter))
                .Append(" kneeDamage=").Append(I(kneeDamage))
                .Append(" kneeHeight=").Append(F2(kneeHeight))
                .Append(" postKneeSlopeScale=").Append(F2(configuredScale))
                .Append(" postKneeSlope=").Append(F2(postKneeSlope))
                .Append(" nominalDamage=").Append(I(damage))
                .Append(" pastKnee=").Append(pastKnee)
                .Append(" special=").Append(special)
                .Append(" | heavyCostEnabled=").Append(B(Plugin.HeavyCostEnabled))
                .Append(" heavyCostDamageThreshold=")
                .Append(settings != null ? I(settings.heavyCostDamageThreshold) : "N/A")
                .Append(" costDamage=").Append(I(costDamage))
                .Append(" costCapApplied=").Append(B(costCapApplied))
                .Append(" remainingHealthBefore=").Append(remainingHealthBefore)
                .Append(" pastHeavyCostThreshold=").Append(pastHeavyCostThreshold)
                .Append(" costBars(normal=")
                .Append(settings != null ? I(settings.normalCostBars) : "N/A")
                .Append(", heavy=")
                .Append(settings != null ? I(settings.heavyCostBars) : "N/A")
                .Append(") chargedThisHit=").Append(B(chargedThisHit))
                .Append(" actualCostBars=").Append(I(actualCostBars))
                .Append(" batteryLife=").Append(F2(batteryLifeBefore))
                .Append("->").Append(F2(batteryLifeAfter))
                .Append(" batteryLifeInt=").Append(I(batteryLifeIntBefore))
                .Append("->").Append(I(batteryLifeIntAfter))
                .Append(" batteryIntDelta=").Append(I(batteryLifeIntBefore - batteryLifeIntAfter))
                .Append(" | health=").Append(healthText)
                .Append(" actualHealthDamage=").Append(actualHealthDamage)
                .Append(" damageResistance=").Append(damageResistance)
                .Append(" | heavySoundThreshold=").Append(I(MaceBehaviour.HeavySmashThreshold))
                .Append(" pastHeavySoundThreshold=").Append(pastHeavySoundThreshold)
                .Append(" | time=").Append(F2(now))
                .Append(" swingSeq=").Append(I(swingSeq))
                .Append(" idleGapBeforeSwing=").Append(F2(idleGapBeforeSwing))
                .Append(" continuedSwing=").Append(B(continuedSwing));

            Plugin.Log?.LogInfo(sb.ToString());
        }
        catch (Exception e)
        {
            WarnFailureOnce(e);
        }
    }

    private static void WarnFailureOnce(Exception e)
    {
        if (_failureWarned)
            return;

        _failureWarned = true;
        Plugin.Log?.LogWarning("[MaceHit] 命中诊断读取/格式化失败（已忽略，不影响命中）：" + e.Message);
    }

    private static string F2(float value)
    {
        return IsFinite(value) ? value.ToString("F2", CultureInfo.InvariantCulture) : "N/A";
    }

    private static string I(int value)
    {
        return value.ToString(CultureInfo.InvariantCulture);
    }

    private static string B(bool value)
    {
        return value ? "True" : "False";
    }

    private static bool IsFinite(float value)
    {
        return !float.IsNaN(value) && !float.IsInfinity(value);
    }
}
