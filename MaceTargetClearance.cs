using System;
using UnityEngine;

namespace Mace;

/// <summary>
/// 命中目标的“净空”计算：目标最低实心碰撞体底部，到其正下方最近可站立支撑面之间的距离。
///
/// 【用途】
///   · 衡量目标本身离地多少。玩家从高处挥锤时，锤子只需把落差补到目标所在高度，
///     而不是一直落到地面，因此有效高度 = 原始落差 - 目标净空；
///   · 普通站在地面的目标净空约等于 0；被击飞/悬空的目标按其实际离地高度扣减。
///
/// 【口径】
///   1) 候选碰撞体来源：有 <c>enemy.Rigidbody.physGrabObject</c> 时取其子物体（原口径）；
///      无物理体时（例如 Ceiling Eye 这类静态敌人只有 Controller/Collider Offset/Collider）
///      退回 <c>enemy.GetComponentsInChildren&lt;Collider&gt;(true)</c> 兜底；
///      再筛选 enabled + activeInHierarchy + 非 Trigger 的 Collider，排除 playerCollision、
///      PlayerOnlyCollision/Triggers/Player 层、名称含 debug / ref plane（不区分大小写）的物体；
///   2) 取合格碰撞体 <c>bounds.min.y</c> 的最小值，记录该碰撞体 <c>bounds.center</c> 的 X/Z；
///   3) 从 (X, minY + 0.05, Z) 向下做物理射线，层与 <c>EnemyGrounded</c> 一致
///      （Default + PhysGrabObject + PhysGrabObjectHinge + PhysGrabObjectCart），忽略 Trigger，
///      法线与 up 的点积 &gt;= 0.35；
///   4) 排除目标自身 / 其他敌人 / 玩家 / 当前 Mace，木箱、推车等合法支撑保留；取最近合格支撑面；
///   5) C = max(0, 最低点 Y - 支撑面 Y)。
///
/// 【安全】
///   · 缺 EnemyRigidbody / physGrabObject 时按无物理体处理（不直接失败），但缺合格 Collider /
///     支撑面，或数值非有限时，一律返回 false，C=0、Valid=false，绝不抛异常影响命中；
///   · 无 EnemyRigidbody 时 playerCollision 比较跳过，相关引用均做 null 安全；
///   · <see cref="LayerMask.GetMask"/> 只在运行时由本 helper 惰性初始化，不在 MonoBehaviour 字段初始化里调用。
/// </summary>
internal static class MaceTargetClearance
{
    /// <summary>射线距离配置非法（&lt;=0 / NaN / Infinity）时的回退值（米）。</summary>
    private const float DefaultRayDistance = 10f;

    /// <summary>射线起点相对最低碰撞体底部的抬高量（米），避免从表面内部起射。</summary>
    private const float RayOriginOffset = 0.05f;

    /// <summary>可站立支撑面的最小法线朝上程度。</summary>
    private const float MinUpDot = 0.35f;

    private const int HitBufferSize = 32;

    // 复用固定缓冲，避免每次命中产生 GC。
    private static readonly RaycastHit[] Hits = new RaycastHit[HitBufferSize];

    // 运行时惰性初始化（GetMask / NameToLayer 不放在 MonoBehaviour 构造或字段初始化里）。
    private static bool _layersInitialized;
    private static int _supportLayerMask;
    private static int _playerOnlyCollisionLayer;
    private static int _triggersLayer;
    private static int _playerLayer;

    /// <summary>一次净空计算的结果；<see cref="Valid"/> = false 时其余字段无意义（Clearance 为 0）。</summary>
    internal struct Result
    {
        public float Clearance;
        public float LowestY;
        public float SupportY;
        public bool Valid;
    }

    /// <summary>
    /// 计算目标净空。永远不抛异常：任何缺失/非法情况都返回 false 并给出 C=0、Valid=false。
    /// </summary>
    internal static bool TryGet(
        Enemy enemy,
        MaceSettings settings,
        PhysGrabObject mace,
        out Result result)
    {
        result = default;

        try
        {
            EnsureLayers();

            if (enemy == null)
                return false;

            // 物理体可能不存在：例如 Ceiling Eye 只有 Enemy/Controller/Collider Offset/Collider，
            // 没有 EnemyRigidbody / PhysGrabObject；此时不直接失败，改走自身 Collider 兜底。
            EnemyRigidbody enemyRigidbody = null;
            PhysGrabObject physGrabObject = null;
            if (enemy.HasRigidbody && enemy.Rigidbody != null)
            {
                enemyRigidbody = enemy.Rigidbody;
                physGrabObject = enemyRigidbody.physGrabObject;
            }

            // 有 PhysGrabObject 时沿用原口径（以其子物体为候选）；
            // 否则退化为敌人自身层级内的 Collider，覆盖无物理体的静态敌人。
            Collider[] colliders = physGrabObject != null
                ? physGrabObject.GetComponentsInChildren<Collider>(true)
                : enemy.GetComponentsInChildren<Collider>(true);
            if (colliders == null || colliders.Length == 0)
                return false;

            Collider lowestCollider = null;
            float lowestY = float.MaxValue;
            for (int i = 0; i < colliders.Length; i++)
            {
                Collider collider = colliders[i];
                if (!IsEligibleTargetCollider(collider, enemyRigidbody))
                    continue;

                float minY = collider.bounds.min.y;
                if (!IsFinite(minY))
                    continue;

                if (lowestCollider == null || minY < lowestY)
                {
                    lowestCollider = collider;
                    lowestY = minY;
                }
            }

            if (lowestCollider == null || !IsFinite(lowestY))
                return false;

            Vector3 center = lowestCollider.bounds.center;
            Vector3 origin = new Vector3(center.x, lowestY + RayOriginOffset, center.z);
            float maxDistance = ResolveRayDistance(settings);

            int hitCount = Physics.RaycastNonAlloc(
                origin,
                Vector3.down,
                Hits,
                maxDistance,
                _supportLayerMask,
                QueryTriggerInteraction.Ignore);

            if (hitCount <= 0)
                return false;

            // RaycastNonAlloc 不保证排序，直接选最近的非敌人/玩家/Mace 可站立面。
            float nearestDistance = float.MaxValue;
            float supportY = 0f;
            bool foundSupport = false;
            for (int i = 0; i < hitCount; i++)
            {
                RaycastHit hit = Hits[i];
                Collider hitCollider = hit.collider;
                if (hitCollider == null)
                    continue;

                if (IsExcludedSupport(hitCollider, mace))
                    continue;

                if (!IsFinite(hit.point.y))
                    continue;

                if (Vector3.Dot(hit.normal, Vector3.up) < MinUpDot)
                    continue;

                if (hit.distance >= nearestDistance)
                    continue;

                nearestDistance = hit.distance;
                supportY = hit.point.y;
                foundSupport = true;
            }

            if (!foundSupport || !IsFinite(supportY))
                return false;

            float clearance = lowestY - supportY;
            if (!IsFinite(clearance))
                return false;
            if (clearance < 0f)
                clearance = 0f;

            result.Clearance = clearance;
            result.LowestY = lowestY;
            result.SupportY = supportY;
            result.Valid = true;
            return true;
        }
        catch (Exception)
        {
            // 净空计算失败绝不能影响命中：静默返回无效结果。
            result = default;
            return false;
        }
    }

    /// <summary>候选碰撞体：enabled + activeInHierarchy + 非 Trigger，且不在排除列表里。</summary>
    private static bool IsEligibleTargetCollider(Collider collider, EnemyRigidbody enemyRigidbody)
    {
        if (collider == null)
            return false;

        if (!collider.enabled || !collider.gameObject.activeInHierarchy || collider.isTrigger)
            return false;

        if (enemyRigidbody != null && enemyRigidbody.playerCollision == collider)
            return false;

        int layer = collider.gameObject.layer;
        if (layer == _playerOnlyCollisionLayer
            || layer == _triggersLayer
            || layer == _playerLayer)
        {
            return false;
        }

        if (HasExcludedName(collider.gameObject.name))
            return false;

        return true;
    }

    /// <summary>支撑面排除：目标自身 / 其他敌人 / 玩家 / 当前 Mace；木箱、推车等保留。</summary>
    private static bool IsExcludedSupport(Collider collider, PhysGrabObject mace)
    {
        if (collider == null)
            return true;

        // 任意敌人（含目标自身）：EnemyRigidbody / Enemy / PhysGrabObject.isEnemy。
        if (collider.GetComponentInParent<EnemyRigidbody>() != null
            || collider.GetComponentInParent<Enemy>() != null)
        {
            return true;
        }

        PhysGrabObject hitPhysGrabObject = collider.GetComponentInParent<PhysGrabObject>();
        if (hitPhysGrabObject != null && hitPhysGrabObject.isEnemy)
            return true;

        // 玩家：按层 + 父链兜底（层检查是主要依据，父链只作补充）。
        int layer = collider.gameObject.layer;
        if (layer == _playerOnlyCollisionLayer
            || layer == _playerLayer
            || collider.GetComponentInParent<PlayerAvatar>() != null)
        {
            return true;
        }

        // 当前 Mace 自身（含其子碰撞体）。
        if (mace != null)
        {
            if (collider.gameObject == mace.gameObject
                || (hitPhysGrabObject != null && hitPhysGrabObject == mace))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasExcludedName(string objectName)
    {
        if (string.IsNullOrEmpty(objectName))
            return false;

        return objectName.IndexOf("debug", StringComparison.OrdinalIgnoreCase) >= 0
            || objectName.IndexOf("ref plane", StringComparison.OrdinalIgnoreCase) >= 0
            || objectName.IndexOf("refplane", StringComparison.OrdinalIgnoreCase) >= 0
            || objectName.IndexOf("ref_plane", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static float ResolveRayDistance(MaceSettings settings)
    {
        float distance = settings != null ? settings.targetClearanceRayDistance : 0f;
        if (!IsFinite(distance) || distance <= 0f)
            return DefaultRayDistance;

        return distance;
    }

    /// <summary>运行时惰性初始化层掩码与排除层索引（不在 MonoBehaviour 构造/字段初始化里调用）。</summary>
    private static void EnsureLayers()
    {
        if (_layersInitialized)
            return;

        _layersInitialized = true;
        _supportLayerMask = LayerMask.GetMask(
            "Default",
            "PhysGrabObject",
            "PhysGrabObjectHinge",
            "PhysGrabObjectCart");
        _playerOnlyCollisionLayer = LayerMask.NameToLayer("PlayerOnlyCollision");
        _triggersLayer = LayerMask.NameToLayer("Triggers");
        _playerLayer = LayerMask.NameToLayer("Player");
    }

    private static bool IsFinite(float value)
    {
        return !float.IsNaN(value) && !float.IsInfinity(value);
    }
}
