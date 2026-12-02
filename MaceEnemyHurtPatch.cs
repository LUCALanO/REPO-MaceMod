using System;
using HarmonyLib;

namespace Mace;

/// <summary>
/// <c>HurtCollider.EnemyHurt(Enemy)</c> 的按实例接管。
///
/// 【职责边界】
///   · 只改「本次挥击要用的伤害/硬直/力度」这几个 prefab 字段，然后原样放行原方法，
///     真正的扣血、击退、硬直、AOE 仍由原版 <c>EnemyHurt</c> 完成。
///   · 普通命中：只把 enemyDamage 换成 MaceBehaviour 锁定的本挥击伤害，其余字段保持 prefab 配置。
///     特殊命中（MaceBalance.IsSpecial）：额外临时改成 VeryHeavy 硬直 + primaryHitForce/Torque。
///   · 主机的额外结算（扣电、播音、AOE）不在这里做：只在原方法返回 true 时回调
///     <c>MaceBehaviour.OnEnemyHurt</c>，由它统一处理。
///
/// 【字段恢复】
///   · Prefix 在 <c>__state</c> 里保存六个字段原值；Postfix 先恢复再回调；
///     Finalizer 兜底恢复且只返回原异常（不吞异常），并避免重复回调 OnEnemyHurt。
/// </summary>
[HarmonyPatch(typeof(HurtCollider), "EnemyHurt", new Type[] { typeof(Enemy) })]
internal class MaceEnemyHurtPatch
{
    /// <summary>单次 EnemyHurt 调用内 Prefix/Postfix/Finalizer 共享的状态。</summary>
    internal sealed class HurtState
    {
        public MaceBehaviour Behaviour;
        public int Damage;

        // 六个将被临时改写的 HurtCollider 字段原值
        public int EnemyDamage;
        public bool EnemyStun;
        public float EnemyStunTime;
        public EnemyType EnemyStunType;
        public float EnemyHitForce;
        public float EnemyHitTorque;

        /// <summary>
        /// 原方法执行前的 EnemyHealth 快照（生命/抗性），仅用于详细诊断。
        /// 无 Health / 已销毁 / 读取失败时为 Invalid，不影响原方法。
        /// </summary>
        public MaceHitDiagnostics.HealthSnapshot HealthBefore;

        /// <summary>是否已恢复，保证 Postfix 与 Finalizer 只恢复一次。</summary>
        public bool Restored;
    }

    private static bool Prefix(HurtCollider __instance, Enemy _enemy, out HurtState __state)
    {
        // 先赋 null：后续任一环节抛异常时 Finalizer 拿到 null 就不会乱恢复。
        __state = null;

        // 仅主机结算；客机 / 非本 mod 的 HurtCollider 完全不动。
        if (!SemiFunc.IsMasterClientOrSingleplayer())
            return true;

        if (!MaceBehaviour.TryGet(__instance, out MaceBehaviour behaviour) || behaviour == null)
            return true;

        // 本挥击锁定的伤害（同一挥击内多次命中不会重掷）；传入本次被命中的敌人用于按目标净空扣减。
        int damage = behaviour.GetDamage(__instance.playerCausingHurt, _enemy);

        HurtState state = new HurtState
        {
            Behaviour = behaviour,
            Damage = damage,
            EnemyDamage = __instance.enemyDamage,
            EnemyStun = __instance.enemyStun,
            EnemyStunTime = __instance.enemyStunTime,
            EnemyStunType = __instance.enemyStunType,
            EnemyHitForce = __instance.enemyHitForce,
            EnemyHitTorque = __instance.enemyHitTorque
        };

        // 先发布 state，再做任何临时写入，确保写入途中异常也能由 Finalizer 恢复。
        __state = state;

        // 原方法执行前取生命/抗性快照（只在主机 + 本 mod 锤子命中时取，不新增全局 patch）。
        state.HealthBefore = MaceHitDiagnostics.CaptureHealth(_enemy);

        // 普通命中：只覆盖伤害，硬直/力度沿用 prefab。
        __instance.enemyDamage = damage;

        // 特殊命中：临时叠加 VeryHeavy 硬直与强击退参数。
        if (MaceBalance.IsSpecial(damage, behaviour.Settings, behaviour.EffectiveBaseDamage))
        {
            __instance.enemyStun = true;
            __instance.enemyStunTime = behaviour.Settings.primaryStunTime;
            __instance.enemyStunType = EnemyType.VeryHeavy;
            __instance.enemyHitForce = behaviour.Settings.primaryHitForce;
            __instance.enemyHitTorque = behaviour.Settings.primaryHitTorque;
        }

        return true;
    }

    private static void Postfix(HurtCollider __instance, Enemy _enemy, HurtState __state, bool __result)
    {
        if (__state == null)
            return;

        // 先恢复字段，再做 mod 侧结算，避免 OnEnemyHurt 抛异常时字段仍处于临时值。
        Restore(__instance, __state);

        // 原方法未真正命中（早退 / 返回 false）时不结算，避免重复 OnEnemyHurt。
        if (!__result || __state.Behaviour == null)
            return;

        // 原方法返回后立刻取一次快照；两者之差即本次 EnemyHurt 的实际扣血（不含后续摔伤）。
        MaceHitDiagnostics.HealthSnapshot healthAfter = MaceHitDiagnostics.CaptureHealth(_enemy);
        __state.Behaviour.OnEnemyHurt(_enemy, __state.Damage, __state.HealthBefore, healthAfter);
    }

    private static Exception Finalizer(HurtCollider __instance, HurtState __state, Exception __exception)
    {
        // 原方法或 Postfix 抛异常时仍恢复字段；异常原样返回，绝不吞掉。
        if (__state != null && !__state.Restored)
            Restore(__instance, __state);

        return __exception;
    }

    private static void Restore(HurtCollider instance, HurtState state)
    {
        instance.enemyDamage = state.EnemyDamage;
        instance.enemyStun = state.EnemyStun;
        instance.enemyStunTime = state.EnemyStunTime;
        instance.enemyStunType = state.EnemyStunType;
        instance.enemyHitForce = state.EnemyHitForce;
        instance.enemyHitTorque = state.EnemyHitTorque;
        state.Restored = true;
    }
}
