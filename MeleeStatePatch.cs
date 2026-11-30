using System;
using HarmonyLib;
using Photon.Pun;

namespace Mace;

/// <summary>
/// <c>ItemMelee.StateSetRPC(int, PhotonMessageInfo)</c> 的后置通知：把原版真正应用后的
/// 状态变化转交 <see cref="MaceBehaviour.OnMeleeStateApplied"/>，由行为脚本判断
/// “真正的新挥击”还是“0.2s 连续重入”。
///
/// 【为什么用 Prefix + Postfix】
///   · Prefix 只读旧状态，用于识别“离开 Swinging”；
///   · 原方法负责状态机本身（含 MasterOnlyRPC 判定与赋值），完全不改；
///   · Postfix 只在 <c>currentState == (State)_newState</c> 且“新旧状态确实不同”时通知，
///     即这次 RPC 真正完成了切换；非法包 / 重复值 / 非 Mace 实例都没有任何副作用。
/// </summary>
[HarmonyPatch(typeof(ItemMelee), "StateSetRPC", new Type[] { typeof(int), typeof(PhotonMessageInfo) })]
internal class MeleeStatePatch
{
    private static void Prefix(ItemMelee __instance, out ItemMelee.State __state)
    {
        __state = __instance.currentState;
    }

    private static void Postfix(ItemMelee __instance, int _newState, ItemMelee.State __state)
    {
        ItemMelee.State newState = (ItemMelee.State)_newState;

        // 原方法未真正应用（MasterOnlyRPC 拒绝 / 非法包）时 currentState 不会等于 _newState。
        if (__instance.currentState != newState)
            return;

        // 新旧相同说明原方法直接跳过赋值，不重复通知。
        if (__state == newState)
            return;

        if (MaceBehaviour.TryGet(__instance, out MaceBehaviour behaviour) && behaviour != null)
            behaviour.OnMeleeStateApplied(__state, newState);
    }
}
