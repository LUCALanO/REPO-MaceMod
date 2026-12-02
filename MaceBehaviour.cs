using System.Collections.Generic;
using Photon.Pun;
using UnityEngine;

namespace Mace;

/// <summary>
/// 重锤（Mace）的行为核心，挂在 Item Mace 根节点，与同物体 <see cref="PhotonView"/> 配合。
///
/// 【职责边界】
///   · 本组件只负责：缓存引用 / 静态注册、下落高度采样与客机上报、按高度算伤害（主机）、
///     每次挥击的扣电 / 命中音效 / 冲击波；
///   · **主目标**的伤害、眩晕、强击退由补丁类处理，本组件绝不重复写这些字段；
///   · 伤害 / 扣电 / AOE 只在主机（或单人）执行，客机只上报高度、播放主机广播的音效。
///
/// 【伤害口径】
///   · 有效高度 = 本次腾空期间玩家最高点 Y - 命中时玩家正下方可落脚地面 Y；
///     即使提前在空中命中，也按完整潜在落差结算，而不是只算已经落下的距离；
///   · 找不到可靠地面时回退到 <see cref="PlayerCollisionController.fallDistance"/>；
///   · 落地后在 <c>settings.landingGrace</c> 内且仍处于
///     <see cref="ItemMelee.State.Swinging"/> 时沿用最后一次总落差；
///   · 远程攻击者用 <c>PhotonView.Owner.ActorNumber</c> 查客机周期性上报的缓存，
///     超过 <c>settings.remoteHeightMaxAge</c> 视为无效（高度 0）；
///   · 一次挥击内首次命中即锁定伤害，后续命中返回同一值；
///   · 连续挥动会话：离开 Swinging 后在 <c>settings.swingContinuationGrace</c> 内重新进入仍视为同一挥击，
///     不重新扣电 / 播音 / AOE / 锁伤；Broken、Unequipped、超过窗口或销毁后才开启真正的新会话。
///
/// 【网络边界】
///   · 客机每 <c>settings.heightReportInterval</c> 用本物体 PhotonView 向 MasterClient 报高度；
///     主机校验“发送者确实是当前抓取者”后按 ActorNumber 缓存；
///   · 命中音效由主机 <c>RpcTarget.All</c> 广播（单机直接播），接收端只接受来自主机的包；
///   · 命中/冲击波/眩晕粒子同样只由主机广播位置，接收端用序列化材质在本地程序化生成，不联网实例化物体；
///   · 所有 RPC 都不递归调用、不修改主目标生命值。
/// </summary>
public class MaceBehaviour : MonoBehaviour
{
    // =================================================================
    // Inspector（Unity：Item Mace 根节点）
    // =================================================================

    /// <summary>
    /// 数值/时序配置资产引用：Unity 中 <c>Create &gt; Mace &gt; Mace Settings</c> 创建资产后拖入本字段。
    /// 刻意不 <c>new</c>：运行时绝不创建或改写配置，缺失时 Awake 直接报错禁用。
    /// </summary>
    public MaceSettings settings;

    /// <summary>普通命中（基础伤害）音效。</summary>
    public Sound critSound;

    /// <summary>
    /// 空中命中音效：仅当目标净空超过阈值、且本次伤害确已高于有效基础伤害（吃到下落增伤）时播放；
    /// 未接线或 Sounds 为空时回退 <see cref="critSound"/>，绝不回退落地重击音。
    /// </summary>
    public Sound airHitSound;

    /// <summary>带下落加成、但未到重击阈值时的落地音效。</summary>
    public Sound smashGroundSound;

    /// <summary>达到重击阈值时的落地音效。</summary>
    public Sound smashGroundHeavySound;

    /// <summary>正常状态模型根节点；损坏时隐藏（null 安全）。</summary>
    public GameObject healthyModel;

    /// <summary>损坏状态模型根节点；正常时隐藏（null 安全）。未接线时损坏仍保持正常模型。</summary>
    public GameObject brokenModel;

    /// <summary>命中粒子候选材质集合；每次爆发随机取一个非 null 材质。空/全 null 时跳过命中视觉。</summary>
    public Material[] hitParticleMaterials = new Material[0];

    /// <summary>冲击波粒子候选材质集合；空或全 null 时回退 <see cref="hitParticleMaterials"/>。</summary>
    public Material[] shockwaveParticleMaterials = new Material[0];

    /// <summary>范围眩晕粒子候选材质集合；空或全 null 时回退 <see cref="hitParticleMaterials"/>。</summary>
    public Material[] stunParticleMaterials = new Material[0];

    /// <summary>命中粒子粒径下限（米）。</summary>
    [Tooltip("命中粒子粒径下限（米）。非法值回退默认，下限大于上限时自动交换。")]
    public float hitParticleMinSize = 0.18f;

    /// <summary>命中粒子粒径上限（米）。</summary>
    [Tooltip("命中粒子粒径上限（米）。")]
    public float hitParticleMaxSize = 0.30f;

    /// <summary>冲击波粒子粒径下限（米）。</summary>
    [Tooltip("冲击波粒子粒径下限（米）。非法值回退默认，下限大于上限时自动交换。")]
    public float shockwaveParticleMinSize = 0.12f;

    /// <summary>冲击波粒子粒径上限（米）。</summary>
    [Tooltip("冲击波粒子粒径上限（米）。")]
    public float shockwaveParticleMaxSize = 0.24f;

    /// <summary>眩晕粒子粒径下限（米）。</summary>
    [Tooltip("眩晕粒子粒径下限（米）。非法值回退默认，下限大于上限时自动交换。")]
    public float stunParticleMinSize = 0.12f;

    /// <summary>眩晕粒子粒径上限（米）。</summary>
    [Tooltip("眩晕粒子粒径上限（米）。")]
    public float stunParticleMaxSize = 0.20f;

    /// <summary>每次命中爆发的粒子数量；&lt;=0 时完全跳过命中效果。</summary>
    public int hitParticleCount = 20;

    /// <summary>每次冲击波爆发的粒子数量；&lt;=0 时完全跳过冲击波效果。不设人为上限，可按需调高密度。</summary>
    [Tooltip("冲击波粒子数量（颗）；<=0 跳过冲击波效果。密度越高越有冲击力，可按需调高。")]
    public int shockwaveParticleCount = 128;

    /// <summary>冲击波粒子环形分布的内径（米），相对命中特效中心。</summary>
    [Tooltip("冲击波内径（米）：环形粒子分布的内边界，相对特效中心。")]
    public float shockwaveParticleInnerRadius = 4f;

    /// <summary>冲击波粒子环形分布的外径（米），相对命中特效中心。</summary>
    [Tooltip("冲击波外径（米）：环形粒子分布的外边界，相对特效中心。")]
    public float shockwaveParticleOuterRadius = 8f;

    /// <summary>冲击波粒子高度的下限（米），相对命中特效中心的垂直偏移。</summary>
    [Tooltip("冲击波高度下限（米）：粒子相对特效中心的垂直位置最小值。")]
    public float shockwaveParticleMinHeight = 0f;

    /// <summary>冲击波粒子高度的上限（米），相对命中特效中心的垂直偏移。</summary>
    [Tooltip("冲击波高度上限（米）：粒子相对特效中心的垂直位置最大值。")]
    public float shockwaveParticleMaxHeight = 1.2f;

    /// <summary>每个被眩晕敌人爆发一次的粒子数量；&lt;=0 时完全跳过眩晕效果。</summary>
    public int stunParticleCount = 10;

    /// <summary>程序化粒子实例的存活时间（秒）；非法或短于 0.1 秒时按 0.1 秒处理。</summary>
    public float particleLifetime = 3f;

    /// <summary>只读配置入口（供补丁/外部读取，避免误改序列化实例）。</summary>
    public MaceSettings Settings
    {
        get { return settings; }
    }

    /// <summary>
    /// 运行时有效基础伤害：优先 BepInEx 配置 <c>BaseDamage</c>，配置未初始化时回退
    /// <c>settings.baseDamage</c>。每次读取都取当前配置值，支持配置即时生效。
    /// </summary>
    internal int EffectiveBaseDamage
    {
        get { return Plugin.ResolveBaseDamage(settings); }
    }

    // =================================================================
    // 常量
    // =================================================================

    /// <summary>“重击”伤害阈值；与 MaceBalance 的 80 基础伤害共同决定音效档位。</summary>
    internal const int HeavySmashThreshold = 250;

    /// <summary>客机上报高度的最小间隔，防止配置成 0 时每帧发 RPC。</summary>
    private const float MinHeightReportInterval = 0.05f;

    /// <summary>最后一次有效总落差的默认时间戳（保证未腾空时不会被 landingGrace 命中）。</summary>
    private const float NoFallTime = -9999f;

    /// <summary>离开 Swinging 后视为同一次连续挥动的默认宽限（秒）；配置非法时回退此值。</summary>
    private const float DefaultSwingContinuationGrace = 0.3f;

    /// <summary>空中命中净空阈值的默认值（米）；配置非法或旧资产读到 0 时回退此值。</summary>
    private const float DefaultAirHitClearanceThreshold = 0.5f;

    /// <summary>与原版玩家/敌人向下找地面一致；Unity 要求 NameToLayer 在 Awake 中调用。</summary>
    private int _groundLayerMask;

    // 复用固定缓冲，避免持锤时每帧地面检测产生 GC。
    private readonly Collider[] _groundOverlaps = new Collider[32];
    private readonly RaycastHit[] _groundHits = new RaycastHit[32];

    // =================================================================
    // 静态注册表（HurtCollider / ItemMelee → 本实例）
    // =================================================================

    private static readonly Dictionary<HurtCollider, MaceBehaviour> ByHurtCollider =
        new Dictionary<HurtCollider, MaceBehaviour>(8);

    private static readonly Dictionary<ItemMelee, MaceBehaviour> ByItemMelee =
        new Dictionary<ItemMelee, MaceBehaviour>(8);

    // =================================================================
    // 缓存引用
    // =================================================================

    private ItemMelee _itemMelee;
    private ItemBattery _itemBattery;
    private PhysGrabObject _physGrabObject;
    private PhotonView _photonView;
    private HurtCollider[] _hurtColliders;

    // 双模型开关状态：只在状态首次初始化或变化时切换。
    private bool _modelStateInitialized;
    private bool _modelStateBroken;

    // 诊断日志去重：只在首次命中视觉 / 首次缺材质 / 首次缺损坏模型时输出，避免刷屏。
    private bool _hitVisualDiagnosed;
    private bool _missingParticleMaterialWarned;
    private bool _missingBrokenModelWarned;

    // =================================================================
    // 运行时状态
    // =================================================================

    /// <summary>组件缺失等致命问题时为 true：所有对外入口安全 no-op。</summary>
    private bool _disabled;

    /// <summary>Awake 是否完整跑完（TryGet 的懒注册只接受已初始化实例）。</summary>
    private bool _initialized;

    /// <summary>本次挥击是否已锁定伤害。</summary>
    private bool _damageLocked;

    /// <summary>本次挥击锁定的伤害值。</summary>
    private int _lockedDamage;

    /// <summary>本次挥击锁定伤害时的原始高度（未扣目标净空），供命中诊断复用。</summary>
    private float _lockedHeight;

    /// <summary>本次挥击锁定伤害时实际参与曲线计算的有效高度（原始高度扣净空后）。</summary>
    private float _lockedEffectiveHeight;

    /// <summary>本次挥击锁定伤害时目标自身的净空（最低碰撞体到下方支撑面的距离）。</summary>
    private float _lockedTargetClearance;

    /// <summary>
    /// 本次挥击锁定伤害时是否按空中命中处理（决定音效通道）。纯数据门槛：
    /// 目标净空超过阈值且伤害高于有效基础伤害；不再参考 Grounded / gravity 等运行时状态。
    /// </summary>
    private bool _lockedIsAirHit;

    /// <summary>本次挥击锁定伤害时净空计算是否有效。</summary>
    private bool _lockedClearanceValid;

    /// <summary>本次挥击锁定伤害时的攻击者，供命中诊断复用；可为 null。</summary>
    private PlayerAvatar _lockedAttacker;

    /// <summary>
    /// 本次挥击是否已播放“首次成功怪命中”音效。
    /// 只控制音效，**不再**同时兼任扣电依据（扣电见 <see cref="_swingCostConsumed"/>）。
    /// </summary>
    private bool _swingHitConsumed;

    /// <summary>
    /// 本次挥击是否已按剩余血量封顶后的计费伤害扣过电。
    /// 与只控制音效的 <see cref="_swingHitConsumed"/> 独立：音效可先触发，扣电仍需等有效目标；
    /// 仅当本次命中 costDamage &gt; 0 时才算消费，否则同一挥击后续有效怪物仍可正常计费。
    /// </summary>
    private bool _swingCostConsumed;

    /// <summary>本次挥击是否已触发冲击波。</summary>
    private bool _swingShockwaveDone;

    /// <summary>本地玩家当前是否处于一次连续腾空；额外跳跃不会中断或重置它。</summary>
    private bool _airborne;

    /// <summary>本次腾空期间玩家 CollisionController 到达的最高世界 Y。</summary>
    private float _airPeakY;

    /// <summary>当前帧最高点到下方地面的总落差；无地面时为 fallDistance 回退值。</summary>
    private float _currentTotalDrop;

    /// <summary>落地时保存的总落差及时间，供短暂落地宽限使用。</summary>
    private float _lastTotalDrop;
    private float _lastTotalDropTime = NoFallTime;

    /// <summary>本次挥击开始/落地时保存的总落差，覆盖锤子晚于身体落地的情况。</summary>
    private float _swingDrop;

    /// <summary>当前是否处于一次连续挥动会话（含离开 Swinging 后宽限内的 0.2s 重入）。</summary>
    private bool _swingSessionActive;

    /// <summary>最近一次离开 Swinging 的时间；仅当 <see cref="_hasSwingExited"/> 为 true 时有效。</summary>
    private float _lastSwingExitTime = NoFallTime;

    /// <summary>是否记录过有效的 Swinging 离开时间，用于区分“首次挥击”与“真正的新挥击”。</summary>
    private bool _hasSwingExited;

    /// <summary>连续挥动会话序号：只有真正的新会话才递增，同一次连续挥动内保持不变。</summary>
    private int _swingSeq;

    /// <summary>当前会话是否为“离开后宽限内重入”的连续挥动。</summary>
    private bool _swingContinued;

    /// <summary>进入当前会话前的空闲间隔（秒）；首次会话 / 无法测量时为 NaN（日志显示 N/A）。</summary>
    private float _swingIdleGap = float.NaN;

    /// <summary>下一次向主机上报高度的绝对时间。</summary>
    private float _nextHeightReportTime;

    /// <summary>主机侧：ActorNumber → 客机上报的高度与收到时间。</summary>
    private readonly Dictionary<int, RemoteHeight> _remoteHeights =
        new Dictionary<int, RemoteHeight>(4);

    /// <summary>本次冲击波中实际被眩晕的敌人位置（复用缓冲，避免每次挥击产生 GC）。</summary>
    private readonly List<Vector3> _stunParticlePositions = new List<Vector3>(8);

    private struct RemoteHeight
    {
        public float Height;
        public float Time;
    }

    // =================================================================
    // 生命周期
    // =================================================================

    private void Awake()
    {
        _groundLayerMask = LayerMask.GetMask("Default", "NavmeshOnly", "PlayerOnlyCollision");

        _itemMelee = GetComponent<ItemMelee>();
        _itemBattery = GetComponent<ItemBattery>();
        _physGrabObject = GetComponent<PhysGrabObject>();
        _photonView = GetComponent<PhotonView>();

        // Hurt Collider 初始可能被 ItemMelee 关掉（GameObject.SetActive(false)），
        // 因此必须包含 inactive 子物体来取，否则会漏掉唯一那一个。
        _hurtColliders = GetComponentsInChildren<HurtCollider>(true);

        // ScriptableObject 资产缺失（未接线 / 资产被删）时 Unity 的 == null 同样成立。
        // 运行时绝不 CreateInstance 兜底：宁可禁用并报错，也不能悄悄用默认值跑。
        if (settings == null)
        {
            Fail("缺少 MaceSettings 资产引用：请在 Unity 中 Create > Mace > Mace Settings 创建资产、"
                + "填好数值后拖到 MaceBehaviour 的 Settings 字段（旧 prefab 内嵌 settings 已不再使用）。");
            return;
        }

        if (_itemMelee == null)
        {
            Fail("缺少 ItemMelee 组件（应挂在 Item Mace 根节点）。");
            return;
        }

        if (_physGrabObject == null)
        {
            Fail("缺少 PhysGrabObject 组件（应挂在 Item Mace 根节点）。");
            return;
        }

        if (_photonView == null)
        {
            Fail("缺少 PhotonView 组件（应挂在 Item Mace 根节点）。");
            return;
        }

        if (_hurtColliders == null || _hurtColliders.Length == 0)
        {
            Fail("找不到任何 HurtCollider（子物体），Mace 无法命中。");
            return;
        }

        if (_hurtColliders.Length > 1)
        {
            Plugin.Log?.LogWarning(
                "[Mace] 发现 " + _hurtColliders.Length
                + " 个 HurtCollider；约定只应有 1 个，全部注册但请检查 prefab。");
        }

        if (_itemBattery == null)
        {
            Fail("缺少 ItemBattery 组件（Mace 的扣电依赖 RemoveFullBar）。");
            return;
        }

        // 静态注册：HurtCollider / ItemMelee 都能反查到本实例。
        ByItemMelee[_itemMelee] = this;
        for (int i = 0; i < _hurtColliders.Length; i++)
        {
            HurtCollider hurtCollider = _hurtColliders[i];
            if (hurtCollider != null)
                ByHurtCollider[hurtCollider] = this;
        }

        _initialized = true;
    }

    private void Start()
    {
        if (_disabled || settings == null || _itemMelee == null)
            return;

        // 原版 SwingHitRPC 里每次怪命中会扣 durabilityDrain（默认 2.5）；
        // 本组件改用 RemoveFullBar 按格扣电，必须把这条私有扣电归零，避免双扣。
        // 工程已 Publicize，直接写字段；不改 prefab 的公开配置。
        _itemMelee.durabilityDrain = 0f;

        // 以下只警告、不覆盖用户在 prefab 上的序列化配置。
        if (_itemMelee.durabilityDrainOnEnemiesAndPVP > 0f)
        {
            Plugin.Log?.LogWarning(
                "[Mace] ItemMelee.durabilityDrainOnEnemiesAndPVP = "
                + _itemMelee.durabilityDrainOnEnemiesAndPVP
                + "；原版 EnemyOrPVPSwingHitRPC 仍会按此扣电，请确认与 RemoveFullBar 的口径一致。");
        }

        // 原版 soundHit 可直接保留：非敌人碰撞播放原锤音，打怪时与自定义 crit/smash 叠加。
        Sound vanillaHit = _itemMelee.soundHit;
        if (vanillaHit == null || vanillaHit.Sounds == null)
        {
            Plugin.Log?.LogError(
                "[Mace] ItemMelee.soundHit 及其 Sounds 数组不能为 null；不使用原版命中音时请设为空数组。");
        }
    }

    private void Update()
    {
        // settings 资产若在运行时被卸载/删除，Unity 的 == null 成立；直接停更，避免读默认/空引用。
        if (_disabled || settings == null)
            return;

        SampleLocalFall();

        // 兜底：Broken / Unequipped 可能由原版 MeleeBreakRPC 直接写 currentState 绕过 StateSetRPC，
        // 这里每帧确保这类状态会强制结束会话，不会因宽限沿用旧伤害/旧扣电。
        EnforceSwingSessionState();

        if (ShouldReportHeight())
            ReportHeightToMaster();

        UpdateBrokenModel();
    }

    private void OnDestroy()
    {
        // 销毁后不允许残留任何连续挥动会话状态；即使对象被复用也会从“真正新会话”重新开始。
        ForceEndSwingSession();

        // 精确反注册：只移除指向本实例的条目，避免误删同物体的其他实例/重建实例。
        // 用 ReferenceEquals 而不是 == null：Unity 已销毁对象的 == null 为真，
        // 但它在字典里仍是有效 key，必须真正移除，否则静态字典会残留。
        if (!ReferenceEquals(_itemMelee, null))
        {
            MaceBehaviour registered;
            if (ByItemMelee.TryGetValue(_itemMelee, out registered) && registered == this)
                ByItemMelee.Remove(_itemMelee);
        }

        if (_hurtColliders != null)
        {
            for (int i = 0; i < _hurtColliders.Length; i++)
            {
                HurtCollider hurtCollider = _hurtColliders[i];
                if (ReferenceEquals(hurtCollider, null))
                    continue;

                MaceBehaviour registered;
                if (ByHurtCollider.TryGetValue(hurtCollider, out registered) && registered == this)
                    ByHurtCollider.Remove(hurtCollider);
            }
        }

        _remoteHeights.Clear();
    }

    // =================================================================
    // 公共契约
    // =================================================================

    /// <summary>由 HurtCollider 反查本实例；未注册时按父链懒注册（仅接受已初始化实例）。</summary>
    public static bool TryGet(HurtCollider hurtCollider, out MaceBehaviour behaviour)
    {
        behaviour = null;
        if (hurtCollider == null)
            return false;

        MaceBehaviour found;
        if (ByHurtCollider.TryGetValue(hurtCollider, out found))
        {
            if (found != null)
            {
                behaviour = found;
                return true;
            }

            // 条目对应的对象已被销毁：顺手清掉，避免长期持有失效引用。
            ByHurtCollider.Remove(hurtCollider);
        }

        found = hurtCollider.GetComponentInParent<MaceBehaviour>();
        if (found != null && found._initialized && !found._disabled)
        {
            ByHurtCollider[hurtCollider] = found;
            behaviour = found;
            return true;
        }

        return false;
    }

    /// <summary>由 ItemMelee 反查本实例；未注册时同物体懒注册（仅接受已初始化实例）。</summary>
    public static bool TryGet(ItemMelee itemMelee, out MaceBehaviour behaviour)
    {
        behaviour = null;
        if (itemMelee == null)
            return false;

        MaceBehaviour found;
        if (ByItemMelee.TryGetValue(itemMelee, out found))
        {
            if (found != null)
            {
                behaviour = found;
                return true;
            }

            // 条目对应的对象已被销毁：顺手清掉，避免长期持有失效引用。
            ByItemMelee.Remove(itemMelee);
        }

        found = itemMelee.GetComponent<MaceBehaviour>();
        if (found != null && found._initialized && !found._disabled)
        {
            ByItemMelee[itemMelee] = found;
            behaviour = found;
            return true;
        }

        return false;
    }

    /// <summary>
    /// 由 <c>MeleeStatePatch</c> 在原版 <c>StateSetRPC</c> 真正应用状态后调用。
    /// 只关心三类变化：进入 <see cref="ItemMelee.State.Swinging"/>、离开 Swinging、进入 Broken/Unequipped。
    /// </summary>
    internal void OnMeleeStateApplied(ItemMelee.State oldState, ItemMelee.State newState)
    {
        if (_disabled)
            return;

        if (newState == ItemMelee.State.Swinging)
        {
            EnterSwinging();
            return;
        }

        if (newState == ItemMelee.State.Broken || newState == ItemMelee.State.Unequipped)
        {
            // 损坏 / 收起后不允许沿用宽限内的旧会话（旧伤害 / 旧扣电）。
            ForceEndSwingSession();
            return;
        }

        if (oldState == ItemMelee.State.Swinging)
            LeaveSwinging();
    }

    /// <summary>
    /// 真正开始一次新挥动会话：清空伤害锁定与“已扣电 / 已播音 / 已冲击波”状态，并让会话序号 +1。
    /// 连续挥动内的 0.2s 重入不会走到这里；只有首次或超过 <c>swingContinuationGrace</c> 才会调用。
    /// </summary>
    public void BeginSwing()
    {
        // 配置资产缺失时不做任何会话初始化（Awake 已禁用；这里兼容运行时资产被卸载）。
        if (_disabled || settings == null)
            return;

        _damageLocked = false;
        _lockedDamage = 0;
        _lockedHeight = 0f;
        _lockedEffectiveHeight = 0f;
        _lockedTargetClearance = 0f;
        _lockedIsAirHit = false;
        _lockedClearanceValid = false;
        _lockedAttacker = null;
        _swingHitConsumed = false;
        _swingCostConsumed = false;
        _swingShockwaveDone = false;

        // 新挥击先清掉旧快照，再捕获当前腾空或刚落地的总落差。
        _swingDrop = 0f;
        if (_physGrabObject != null && _physGrabObject.grabbedLocal)
            _swingDrop = GetLocalHeight();

        _swingSeq++;
        _swingSessionActive = true;
        _swingContinued = false;
        _swingIdleGap = _hasSwingExited ? Time.time - _lastSwingExitTime : float.NaN;
        _hasSwingExited = false;
    }

    /// <summary>
    /// 进入 Swinging：
    ///   · 会话仍活动 / 仍在 Swinging → 重复通知，直接忽略，不重置任何状态；
    ///   · 上一次离开 Swinging 不超过宽限窗口 → 同一次连续挥动，保留伤害锁定 / 扣电 / 音效 / 冲击波 / 高度快照；
    ///   · 首次或超过窗口 → 调用 <see cref="BeginSwing"/> 开启真正的新会话。
    /// </summary>
    private void EnterSwinging()
    {
        if (_swingSessionActive)
            return;

        float grace = ResolveSwingContinuationGrace();
        float idleGap = _hasSwingExited
            ? Mathf.Max(0f, Time.time - _lastSwingExitTime)
            : float.NaN;

        if (_hasSwingExited && idleGap <= grace)
        {
            // 连续重入：不重新扣电 / 播音 / AOE，也不重新捕捉 _swingDrop。
            _swingSessionActive = true;
            _swingContinued = true;
            _swingIdleGap = idleGap;
            _hasSwingExited = false;
            return;
        }

        BeginSwing();
    }

    /// <summary>离开 Swinging：记录退出时间，开启连续挥动宽限窗口。</summary>
    private void LeaveSwinging()
    {
        if (!_swingSessionActive)
            return;

        _swingSessionActive = false;
        _lastSwingExitTime = Time.time;
        _hasSwingExited = true;
    }

    /// <summary>
    /// 强制关闭当前会话并清除宽限资格：Broken / Unequipped / 销毁后，下一次 Swinging 必定
    /// 走 <see cref="BeginSwing"/> 开启真正的新会话（重新扣电 / 锁伤 / 捕捉高度）。
    ///
    /// 注意：这里刻意不清空 <see cref="_swingHitConsumed"/> / <see cref="_swingCostConsumed"/> /
    /// <see cref="_damageLocked"/>，
    /// 避免“状态刚变 Broken/Unequipped、伤害碰撞体还没关掉”的同一帧里出现一次
    /// 既不算旧会话又会被重新计费的命中；真正的清理由下一次 BeginSwing 完成。
    /// </summary>
    private void ForceEndSwingSession()
    {
        _swingSessionActive = false;
        _hasSwingExited = false;
        _lastSwingExitTime = NoFallTime;
    }

    /// <summary>
    /// 每帧兜底：原版 <c>MeleeBreakRPC</c> / <c>MeleeFixRPC</c> 会直接写 currentState，绕过 StateSetRPC。
    /// 一旦处于 Broken / Unequipped，立即强制结束会话，避免宽限窗口被沿用。
    /// </summary>
    private void EnforceSwingSessionState()
    {
        if (_itemMelee == null)
            return;

        ItemMelee.State state = _itemMelee.currentState;
        if (state != ItemMelee.State.Broken && state != ItemMelee.State.Unequipped)
            return;

        if (_swingSessionActive || _hasSwingExited)
            ForceEndSwingSession();
    }

    /// <summary>宽限值安全化：NaN/Infinity 回退 0.3，负值回退 0，其余原样。</summary>
    private float ResolveSwingContinuationGrace()
    {
        if (settings == null)
            return DefaultSwingContinuationGrace;

        float grace = settings.swingContinuationGrace;
        if (float.IsNaN(grace) || float.IsInfinity(grace))
            return DefaultSwingContinuationGrace;

        return grace < 0f ? 0f : grace;
    }

    /// <summary>当前连续挥动会话序号（只有真正的新会话才递增），供命中诊断读取。</summary>
    internal int SwingSeq
    {
        get { return _swingSeq; }
    }

    /// <summary>当前会话是否为宽限内的连续重入（true 表示 0.2s 重入，而不是新挥动）。</summary>
    internal bool SwingContinued
    {
        get { return _swingContinued; }
    }

    /// <summary>进入当前会话前的空闲间隔（秒）；首次 / 无法测量时为 NaN。</summary>
    internal float SwingIdleGap
    {
        get { return _swingIdleGap; }
    }

    /// <summary>
    /// 旧签名：无目标信息，按原始高度结算（目标净空按 0 处理）。推荐改用带 <see cref="Enemy"/> 的重载。
    /// </summary>
    public int GetDamage(PlayerAvatar attacker)
    {
        return GetDamage(attacker, null);
    }

    /// <summary>
    /// 仅主机用于伤害结算。一次挥击内首次调用按攻击者原始高度与目标净空计算并锁定，后续返回同一值。
    ///
    /// 有效高度 = max(0, 原始高度 - 目标净空 C)，C 由 <see cref="MaceTargetClearance"/> 计算：
    ///   · 目标站在地面时 C≈0，与原逻辑一致；
    ///   · 目标被击飞/悬空时按实际离地高度扣减，避免把锤子一路落到地面的落差算进伤害；
    ///   · target 为 null 或净空无效时 C=0、clearanceValid=false。
    ///
    /// 客机调用返回 0（伤害不由客机结算）。
    /// </summary>
    public int GetDamage(PlayerAvatar attacker, Enemy target)
    {
        if (_disabled || settings == null)
            return 0;

        if (!SemiFunc.IsMasterClientOrSingleplayer())
            return 0;

        if (_damageLocked)
            return _lockedDamage;

        float rawHeight = attacker != null && attacker.isLocal
            ? GetLocalHeight()
            : GetRemoteHeight(attacker);
        if (!IsFinite(rawHeight) || rawHeight < 0f)
            rawHeight = 0f;

        // 目标净空：所有目标都尝试计算；缺目标/无物理体/无支撑等失败时 C=0、valid=false。
        float clearance = 0f;
        bool clearanceValid = false;
        if (target != null)
        {
            MaceTargetClearance.Result clearanceResult;
            if (MaceTargetClearance.TryGet(target, settings, _physGrabObject, out clearanceResult))
            {
                clearance = clearanceResult.Clearance;
                clearanceValid = clearanceResult.Valid;
            }
        }
        if (!IsFinite(clearance) || clearance < 0f)
            clearance = 0f;

        float effectiveHeight = rawHeight - clearance;
        if (!IsFinite(effectiveHeight) || effectiveHeight < 0f)
            effectiveHeight = 0f;

        int damage = MaceBalance.ComputeDamage(effectiveHeight, settings, EffectiveBaseDamage);
        if (damage < 0)
            damage = 0;

        // 空中音效门槛与伤害强相关，必须在 damage 计算之后再判定。
        bool isAirHit = ResolveIsAirHit(clearance, damage);

        // 详细诊断开启时由 [MaceHit] 一条日志统一覆盖高度/伤害，避免同一命中出现两条重复日志。
        if (settings.debugHeightLogging && !Plugin.DetailedHitLoggingEnabled)
        {
            string attackerName = attacker != null ? attacker.name : "<none>";
            string source = attacker != null && attacker.isLocal ? "local" : "remote";

            // 第二拐点来自配置的伤害值反推高度；非法/未启用时显示 N/A。
            MaceBalance.TryComputeKneeInfo(
                settings, EffectiveBaseDamage,
                out _, out _, out _, out _,
                out float secondKneeHeightInfo, out _);
            string secondKneeHeightText = IsFinite(secondKneeHeightInfo)
                ? secondKneeHeightInfo.ToString("F2")
                : "N/A";
            string pastSecondKneeText = IsFinite(secondKneeHeightInfo)
                ? (effectiveHeight > secondKneeHeightInfo).ToString()
                : "N/A";

            Plugin.Log?.LogInfo(
                "[Mace] 高度结算 attacker=" + attackerName
                + " source=" + source
                + " rawHeight=" + rawHeight.ToString("F2")
                + " clearance=" + clearance.ToString("F2")
                + " clearanceValid=" + clearanceValid
                + " effectiveHeight=" + effectiveHeight.ToString("F2")
                + " isAirHit=" + isAirHit
                + " damage=" + damage
                + " secondKneeHeight=" + secondKneeHeightText
                + " pastSecondKnee=" + pastSecondKneeText);
        }

        _lockedHeight = rawHeight;
        _lockedEffectiveHeight = effectiveHeight;
        _lockedTargetClearance = clearance;
        _lockedClearanceValid = clearanceValid;
        _lockedIsAirHit = isAirHit;
        _lockedAttacker = attacker;
        _lockedDamage = damage;
        _damageLocked = true;
        return damage;
    }

    /// <summary>
    /// 是否为空中命中（决定命中音效通道）。纯数据门槛，刻意不读取 <c>Enemy.Grounded</c>、
    /// <c>Rigidbody.gravity</c> 或“无物理体特殊目标”等运行时状态：
    ///   · 目标净空 C &gt; 阈值（<c>settings.airHitClearanceThreshold</c>）；
    ///   · 且本次调整净空后的伤害 &gt; 有效基础伤害（说明确实吃到了下落增伤）。
    /// 因此低净空的零重力贴地怪（如 Shadow / Robe，C 仅 0.10 / 0.06）不再被误判为空中；
    /// 即使真的悬空，只要伤害没有高于基础值，也按普通地面档处理。
    /// 阈值非法或旧资产读到 0 时回退 0.5 米。
    /// </summary>
    private bool ResolveIsAirHit(float clearance, int damage)
    {
        // 先判伤害：未吃增伤就不该走空中音效，也就无需再读阈值。
        if (damage <= EffectiveBaseDamage)
            return false;

        return clearance > ResolveAirHitClearanceThreshold();
    }

    /// <summary>空中命中净空阈值安全化：NaN/Infinity/&lt;=0 回退 0.5 米。</summary>
    private float ResolveAirHitClearanceThreshold()
    {
        float threshold = settings != null ? settings.airHitClearanceThreshold : 0f;
        if (!IsFinite(threshold) || threshold <= 0f)
            return DefaultAirHitClearanceThreshold;

        return threshold;
    }

    /// <summary>本次挥击锁定的原始高度（未扣目标净空，米），供命中诊断读取；未锁定时为 0。</summary>
    public float LockedHeight
    {
        get { return _lockedHeight; }
    }

    /// <summary>本次挥击锁定的有效高度（扣净空后、实际参与曲线计算，米）；未锁定时为 0。</summary>
    public float LockedEffectiveHeight
    {
        get { return _lockedEffectiveHeight; }
    }

    /// <summary>本次挥击锁定时目标自身的净空（米）；未锁定/无效时为 0。</summary>
    public float LockedTargetClearance
    {
        get { return _lockedTargetClearance; }
    }

    /// <summary>
    /// 本次挥击锁定时是否按空中命中处理（音效门槛）：净空超阈值且伤害高于有效基础伤害。
    /// </summary>
    public bool LockedIsAirHit
    {
        get { return _lockedIsAirHit; }
    }

    /// <summary>本次挥击锁定时净空计算是否有效。</summary>
    public bool LockedClearanceValid
    {
        get { return _lockedClearanceValid; }
    }

    /// <summary>本次挥击锁定伤害时的攻击者，供命中诊断读取；可为 null。</summary>
    public PlayerAvatar LockedAttacker
    {
        get { return _lockedAttacker; }
    }

    /// <summary>
    /// 仅主机在“成功命中一只怪”后调用（碰墙不会调用）：
    /// 首次成功命中广播一次音效；按“命中前剩余血量封顶”的计费伤害每次挥击最多扣一次电；
    /// 特殊伤害的首次命中额外触发一次冲击波。
    ///
    /// 扣电口径：<c>costDamage = healthBefore 有效 ? clamp(HealthCurrent, 0, nominalDamage) : nominalDamage</c>，
    /// 刻意不使用 healthAfter 差值或 damageResistance，避免把抗性/后结算摔伤混进扣电。
    /// 音效 / AOE / 伤害 / 特殊命中判断仍按名义伤害 nominalDamage。
    ///
    /// <paramref name="healthBefore"/> / <paramref name="healthAfter"/> 由补丁在
    /// <c>HurtCollider.EnemyHurt</c> 调用前后各取一次快照；healthBefore 用于扣电封顶，
    /// 两者差值仅用于详细诊断（天然不含后结算的摔伤）。
    /// </summary>
    internal void OnEnemyHurt(
        Enemy enemy,
        int damage,
        MaceHitDiagnostics.HealthSnapshot healthBefore,
        MaceHitDiagnostics.HealthSnapshot healthAfter)
    {
        if (_disabled || settings == null || enemy == null)
            return;

        if (!SemiFunc.IsMasterClientOrSingleplayer())
            return;

        bool diagnostics = Plugin.DetailedHitLoggingEnabled;
        bool heavyCostEnabled = Plugin.HeavyCostEnabled;

        // 按“命中前剩余血量”给计费伤害封顶：无 Health 时回退名义伤害；
        // 只有 healthBefore 有效且 0 <= 剩余血量 < 名义伤害时才标记封顶。
        // 不使用 healthAfter 差值或抗性。
        int costDamage;
        bool costCapApplied;
        if (healthBefore.Valid)
        {
            int remaining = healthBefore.HealthCurrent;
            costCapApplied = remaining >= 0 && remaining < damage;
            if (remaining < 0)
                remaining = 0;
            else if (remaining > damage)
                remaining = damage;
            costDamage = remaining;
        }
        else
        {
            costDamage = damage;
            costCapApplied = false;
        }

        bool chargedThisHit = false;
        int actualCostBars = 0;

        // 扣电前实际读取（关闭诊断时不产生额外工作）。
        float batteryLifeBefore = 0f;
        int batteryLifeIntBefore = 0;
        if (diagnostics)
        {
            batteryLifeBefore = _itemBattery != null ? _itemBattery.batteryLife : 0f;
            batteryLifeIntBefore = _itemBattery != null ? _itemBattery.batteryLifeInt : 0;
        }

        // 音效：每次挥击第一次成功怪命中，一次；与是否实际扣电无关。
        // 空中/地面由主机按本挥击锁定的 isAirHit（净空超阈值 + 伤害高于基础值）决定，
        // 并通过 RPC 下发给所有端；低净空零重力贴地怪会走普通地面档。
        if (!_swingHitConsumed)
        {
            _swingHitConsumed = true;
            PlayHitSound(damage, GetEnemyPoint(enemy), _lockedIsAirHit);
        }

        // 扣电：本次挥击尚未消费、且封顶后的计费伤害 > 0 时执行一次。
        // costDamage <= 0（例如首次命中的目标已无血）不消费，允许同一挥击后续有效怪物正常计费。
        if (!_swingCostConsumed && costDamage > 0)
        {
            // 关闭高伤害多倍扣电时，无论伤害多少都只按普通档扣电；
            // costDamage 的 min(nominal, healthBefore) 封顶逻辑不受影响。
            actualCostBars = heavyCostEnabled
                ? MaceBalance.CostBars(costDamage, settings)
                : settings.normalCostBars;

            if (actualCostBars > 0 && _itemBattery != null)
                _itemBattery.RemoveFullBar(actualCostBars);

            _swingCostConsumed = true;
            chargedThisHit = actualCostBars > 0;
        }

        // 扣电后实际读取，用于证明到底扣了几格。
        float batteryLifeAfter = 0f;
        int batteryLifeIntAfter = 0;
        if (diagnostics)
        {
            batteryLifeAfter = _itemBattery != null ? _itemBattery.batteryLife : 0f;
            batteryLifeIntAfter = _itemBattery != null ? _itemBattery.batteryLifeInt : 0;
        }

        // 纯视觉：每次成功命中都广播一次命中粒子（不参与扣电/音效/伤害结算）。
        BroadcastEnemyHitParticle(GetEnemyPoint(enemy));

        // 特殊伤害：每次挥击最多一次冲击波，不伤主目标、不走 Health.Hurt。
        if (!_swingShockwaveDone && MaceBalance.IsSpecial(damage, settings, EffectiveBaseDamage))
        {
            _swingShockwaveDone = true;
            ApplyShockwave(enemy);
        }

        // 详细诊断：每次成功命中只输出一条日志，且自身异常绝不影响命中。
        if (diagnostics)
        {
            MaceHitDiagnostics.LogEnemyHit(
                this,
                enemy,
                damage,
                costDamage,
                costCapApplied,
                chargedThisHit,
                actualCostBars,
                batteryLifeBefore,
                batteryLifeAfter,
                batteryLifeIntBefore,
                batteryLifeIntAfter,
                healthBefore,
                healthAfter,
                _lockedHeight,
                _lockedTargetClearance,
                _lockedEffectiveHeight,
                _lockedIsAirHit,
                _lockedClearanceValid);
        }
    }

    // =================================================================
    // 高度采样 / 上报
    // =================================================================

    /// <summary>
    /// 仅在本机抓着锤子时采样。一次连续腾空只记录一个最高点，额外跳跃不会清空；
    /// 起跳后 Grounded 可能短暂仍为 true，因此上升速度大于阈值也视为已经腾空。
    /// </summary>
    private void SampleLocalFall()
    {
        if (_physGrabObject == null || !_physGrabObject.grabbedLocal)
            return;

        PlayerController controller = PlayerController.instance;
        if (controller == null || controller.CollisionController == null)
            return;

        PlayerCollisionController collision = controller.CollisionController;
        if (SemiFunc.MenuLevel()
            || (controller.playerAvatarScript != null && controller.playerAvatarScript.fallDamageResetState)
            || controller.featherTimer > 0f
            || controller.antiGravityTimer > 0f)
        {
            ResetLocalDrop();
            return;
        }

        float verticalVelocity = controller.rb != null ? controller.rb.linearVelocity.y : 0f;
        bool grounded = collision.Grounded;
        bool onEnemy = grounded && IsStandingOnEnemy(controller.CollisionGrounded);
        bool airborne = !grounded || onEnemy || verticalVelocity > 0.1f;
        float currentY = collision.transform.position.y;

        if (!airborne)
        {
            if (!_airborne)
                return;

            // 只有真地面才结束腾空。落地时重新测一次，保存最高点到最终落点的总落差。
            float landedDrop;
            if (TryGetTotalDrop(collision, _airPeakY, out landedDrop))
                _currentTotalDrop = landedDrop;

            float now = Time.time;
            bool replaceLast = now - _lastTotalDropTime > settings.landingGrace
                || _currentTotalDrop >= _lastTotalDrop;
            if (replaceLast)
            {
                _lastTotalDrop = _currentTotalDrop;
                _lastTotalDropTime = now;
            }

            // 若身体先落地而锤子仍在挥击，把落差保留到本次挥击结束。
            if (_itemMelee != null && _itemMelee.currentState == ItemMelee.State.Swinging)
                _swingDrop = Mathf.Max(_swingDrop, _lastTotalDrop);

            _airborne = false;
            return;
        }

        if (!_airborne)
        {
            _airborne = true;
            _airPeakY = currentY;
            _currentTotalDrop = 0f;
        }
        else if (currentY > _airPeakY)
        {
            _airPeakY = currentY;
        }

        float totalDrop;
        _currentTotalDrop = TryGetTotalDrop(collision, _airPeakY, out totalDrop)
            ? totalDrop
            : GetFallDistanceFallback(collision);
    }

    /// <summary>本地高度：优先取总落差；挥击快照覆盖身体先落地、锤子后命中的情况。</summary>
    private float GetLocalHeight()
    {
        bool swinging = _itemMelee != null && _itemMelee.currentState == ItemMelee.State.Swinging;

        if (_airborne)
            return swinging ? Mathf.Max(_swingDrop, _currentTotalDrop) : _currentTotalDrop;

        PlayerController controller = PlayerController.instance;
        if (controller != null && controller.CollisionController != null
            && !controller.CollisionController.Grounded)
        {
            float fallback = GetFallDistanceFallback(controller.CollisionController);
            return swinging ? Mathf.Max(_swingDrop, fallback) : fallback;
        }

        if (swinging)
        {
            float recentDrop = Time.time - _lastTotalDropTime <= settings.landingGrace
                ? _lastTotalDrop
                : 0f;
            return Mathf.Max(_swingDrop, recentDrop);
        }

        return 0f;
    }

    private bool TryGetTotalDrop(
        PlayerCollisionController collision,
        float peakY,
        out float totalDrop)
    {
        totalDrop = 0f;
        float maxDistance = settings.groundRaycastDistance;
        if (!IsFinite(maxDistance) || maxDistance <= 0f)
            return false;

        Vector3 origin = collision.transform.position + Vector3.up * 0.1f;
        int hitCount = Physics.RaycastNonAlloc(
            origin,
            Vector3.down,
            _groundHits,
            maxDistance,
            _groundLayerMask,
            QueryTriggerInteraction.Ignore);

        // RaycastNonAlloc 不保证排序，直接选最近的非怪物可落脚面。
        float nearestDistance = float.MaxValue;
        float groundY = 0f;
        bool foundGround = false;
        for (int i = 0; i < hitCount; i++)
        {
            RaycastHit hit = _groundHits[i];
            if (IsEnemyCollider(hit.collider))
                continue;

            PhysGrabObject hitPhysObject = hit.collider.GetComponentInParent<PhysGrabObject>();
            if (hitPhysObject != null && hitPhysObject == _physGrabObject)
                continue;

            if (Vector3.Dot(hit.normal, Vector3.up) < 0.35f)
                continue;

            if (hit.distance >= nearestDistance)
                continue;

            nearestDistance = hit.distance;
            groundY = hit.point.y;
            foundGround = true;
        }

        if (!foundGround)
            return false;

        totalDrop = Mathf.Max(0f, peakY - groundY);
        return IsFinite(totalDrop);
    }

    /// <summary>用原版玩家 Grounded 的重叠球参数，判断当前是否实际站在怪物身上。</summary>
    private bool IsStandingOnEnemy(PlayerCollisionGrounded collisionGrounded)
    {
        if (collisionGrounded == null)
            return false;

        SphereCollider sphere = collisionGrounded.GetComponent<SphereCollider>();
        if (sphere == null)
            return false;

        int count = Physics.OverlapSphereNonAlloc(
            collisionGrounded.transform.position,
            sphere.radius,
            _groundOverlaps,
            collisionGrounded.LayerMask);

        for (int i = 0; i < count; i++)
        {
            if (IsEnemyCollider(_groundOverlaps[i]))
                return true;
        }

        return false;
    }

    private static bool IsEnemyCollider(Collider collider)
    {
        if (collider == null)
            return false;

        PhysGrabObject physObject = collider.GetComponentInParent<PhysGrabObject>();
        if (physObject != null && physObject.isEnemy)
            return true;

        return collider.GetComponentInParent<EnemyRigidbody>() != null
            || collider.GetComponentInParent<Enemy>() != null;
    }

    private static float GetFallDistanceFallback(PlayerCollisionController collision)
    {
        float distance = collision.fallDistance;
        return IsFinite(distance) && distance > 0f ? distance : 0f;
    }

    private void ResetLocalDrop()
    {
        _airborne = false;
        _airPeakY = 0f;
        _currentTotalDrop = 0f;
        _lastTotalDrop = 0f;
        _lastTotalDropTime = NoFallTime;
        _swingDrop = 0f;
    }

    private bool ShouldReportHeight()
    {
        // 主机（含单人）不发送；客机只在抓着锤子时上报。
        if (!SemiFunc.IsMultiplayer() || SemiFunc.IsMasterClient())
            return false;

        if (_physGrabObject == null || !_physGrabObject.grabbedLocal)
            return false;

        if (_photonView == null)
            return false;

        return Time.time >= _nextHeightReportTime;
    }

    private void ReportHeightToMaster()
    {
        float interval = settings.heightReportInterval;
        if (!IsFinite(interval) || interval < MinHeightReportInterval)
            interval = MinHeightReportInterval;

        _nextHeightReportTime = Time.time + interval;

        float height = GetLocalHeight();
        if (!IsFinite(height) || height < 0f)
            height = 0f;

        _photonView.RPC(nameof(ReportHeightRPC), RpcTarget.MasterClient, height);
    }

    /// <summary>
    /// 主机接收客机高度。校验：本端是主机、发送者存在、高度有限非负、
    /// 且发送者对应的 PlayerAvatar.PhysGrabber 正在抓本物品。
    /// </summary>
    [PunRPC]
    private void ReportHeightRPC(float height, PhotonMessageInfo info = default(PhotonMessageInfo))
    {
        if (!SemiFunc.IsMasterClientOrSingleplayer())
            return;

        if (info.Sender == null)
            return;

        if (!IsFinite(height) || height < 0f)
            return;

        int actorNumber = info.Sender.ActorNumber;
        if (!IsGrabbedByActor(actorNumber))
            return;

        RemoteHeight entry;
        entry.Height = height;
        entry.Time = Time.time;
        _remoteHeights[actorNumber] = entry;
    }

    private bool IsGrabbedByActor(int actorNumber)
    {
        if (_physGrabObject == null || _physGrabObject.playerGrabbing == null)
            return false;

        List<PhysGrabber> grabbing = _physGrabObject.playerGrabbing;
        for (int i = 0; i < grabbing.Count; i++)
        {
            PhysGrabber grabber = grabbing[i];
            if (grabber == null)
                continue;

            PlayerAvatar avatar = grabber.playerAvatar;
            if (avatar == null || avatar.photonView == null || avatar.photonView.Owner == null)
                continue;

            if (avatar.photonView.Owner.ActorNumber == actorNumber)
                return true;
        }

        return false;
    }

    private float GetRemoteHeight(PlayerAvatar attacker)
    {
        if (attacker == null || attacker.photonView == null || attacker.photonView.Owner == null)
            return 0f;

        int actorNumber = attacker.photonView.Owner.ActorNumber;

        RemoteHeight entry;
        if (!_remoteHeights.TryGetValue(actorNumber, out entry))
            return 0f;

        float maxAge = settings.remoteHeightMaxAge;
        if (!IsFinite(maxAge) || maxAge <= 0f || Time.time - entry.Time > maxAge)
        {
            _remoteHeights.Remove(actorNumber);
            return 0f;
        }

        return entry.Height;
    }

    // =================================================================
    // 命中音效
    // =================================================================

    /// <summary>
    /// 音效档位：
    ///   · 空中命中（isAirHit：净空超阈值且伤害高于有效基础伤害）→ 只播 airHitSound；
    ///     未接线/空时回退 critSound，绝不再播落地重击音；
    ///   · 地面命中（含“悬空但未吃到增伤”和低净空零重力贴地怪）→ 基础伤害 crit；
    ///     基础~250 → crit + smashGround；≥250 → crit + smashGroundHeavy。
    /// 主机在多人时走 RpcTarget.All（本人也会执行）并把 isAirHit 一并下发，单机直接播。
    /// </summary>
    private void PlayHitSound(int damage, Vector3 position, bool isAirHit)
    {
        if (SemiFunc.IsMultiplayer() && _photonView != null)
        {
            _photonView.RPC(nameof(HitSoundRPC), RpcTarget.All, position, damage, isAirHit);
            return;
        }

        PlayHitSoundLocal(damage, position, isAirHit);
    }

    [PunRPC]
    private void HitSoundRPC(
        Vector3 position,
        int damage,
        bool isAirHit,
        PhotonMessageInfo info = default(PhotonMessageInfo))
    {
        // 只接受主机广播，防止客机伪造命中音；所有端一律使用主机下发的 isAirHit。
        if (!SemiFunc.MasterOnlyRPC(info))
            return;

        PlayHitSoundLocal(damage, position, isAirHit);
    }

    private void PlayHitSoundLocal(int damage, Vector3 position, bool isAirHit)
    {
        // 兼容运行时资产缺失：RPC 接收端即使没有 settings 也不能 NRE。
        if (settings == null)
            return;

        if (isAirHit)
        {
            // 空中命中：只播空中音；未接线/空时回退普通命中音，绝不播 smashGround / smashGroundHeavy。
            if (airHitSound != null && airHitSound.Sounds != null && airHitSound.Sounds.Length > 0)
                PlaySoundSafe(airHitSound, position);
            else
                PlaySoundSafe(critSound, position);

            return;
        }

        PlaySoundSafe(critSound, position);

        if (damage >= HeavySmashThreshold)
        {
            PlaySoundSafe(smashGroundHeavySound, position);
        }
        else if (MaceBalance.IsSpecial(damage, settings, EffectiveBaseDamage))
        {
            PlaySoundSafe(smashGroundSound, position);
        }
    }

    private static void PlaySoundSafe(Sound sound, Vector3 position)
    {
        if (sound == null || sound.Sounds == null || sound.Sounds.Length == 0)
            return;

        sound.Play(position);
    }

    // =================================================================
    // 冲击波（特殊伤害，仅主机）
    // =================================================================

    /// <summary>
    /// 以命中怪位置为中心，对 EnemyDirector.enemiesSpawned 内 aoeRadius 范围内的其他 Enemy：
    /// 有眩晕状态则刷新眩晕；有 Rigidbody 则用 FreezeForces 施加水平向外 + 向上力及侧向扭矩。
    /// 不调用 EnemyHealth.Hurt，不重复结算主目标。
    /// </summary>
    private void ApplyShockwave(Enemy mainTarget)
    {
        Vector3 center = GetEnemyPoint(mainTarget);

        // 纯视觉：即使范围内没有其他敌人也播放冲击波；
        // 环形范围/高度只影响视觉，不改变 AOE 判定（AOE 半径仍看 settings.aoeRadius）。
        float innerRadius = SanitizeShockwaveRadius(shockwaveParticleInnerRadius, 4f);
        float outerRadius = SanitizeShockwaveRadius(shockwaveParticleOuterRadius, 8f);
        float minHeight = SanitizeShockwaveHeight(shockwaveParticleMinHeight, 0f);
        float maxHeight = SanitizeShockwaveHeight(shockwaveParticleMaxHeight, 1.2f);

        // 内外径颠倒 / 高度上下限颠倒时交换，保证传给各端的区间合法。
        if (innerRadius > outerRadius)
        {
            float swapRadius = innerRadius;
            innerRadius = outerRadius;
            outerRadius = swapRadius;
        }

        if (minHeight > maxHeight)
        {
            float swapHeight = minHeight;
            minHeight = maxHeight;
            maxHeight = swapHeight;
        }

        BroadcastShockwaveParticle(center, innerRadius, outerRadius, minHeight, maxHeight);

        EnemyDirector director = EnemyDirector.instance;
        if (director == null || director.enemiesSpawned == null)
            return;

        float radius = settings.aoeRadius;
        if (!IsFinite(radius) || radius <= 0f)
            return;

        float radiusSqr = radius * radius;
        float forceMagnitude = settings.aoeHitForce;
        float upwardForce = settings.aoeUpwardForce;
        float torqueMagnitude = settings.aoeHitTorque;
        float stunTime = settings.aoeStunTime;

        // 非法配置按 0 处理，避免把 NaN/Infinity 写进 Unity 物理。
        if (!IsFinite(forceMagnitude)) forceMagnitude = 0f;
        if (!IsFinite(upwardForce)) upwardForce = 0f;
        if (!IsFinite(torqueMagnitude)) torqueMagnitude = 0f;
        if (!IsFinite(stunTime) || stunTime < 0f) stunTime = 0f;

        _stunParticlePositions.Clear();

        List<EnemyParent> spawned = director.enemiesSpawned;
        for (int i = 0; i < spawned.Count; i++)
        {
            EnemyParent parent = spawned[i];
            if (parent == null)
                continue;

            Enemy other = parent.Enemy;
            if (other == null || other == mainTarget)
                continue;

            Vector3 delta = GetEnemyPoint(other) - center;
            float distanceSqr = delta.sqrMagnitude;
            if (distanceSqr > radiusSqr)
                continue;

            if (stunTime > 0f && other.HasStateStunned && other.StateStunned != null)
            {
                other.StateStunned.Set(stunTime);
                _stunParticlePositions.Add(GetEnemyPoint(other));
            }

            if (!other.HasRigidbody || other.Rigidbody == null)
                continue;

            // 三个力度都为 0 时不要调用 FreezeForces：它会把目标速度清零，等于额外定身。
            if (forceMagnitude == 0f && upwardForce == 0f && torqueMagnitude == 0f)
                continue;

            // 范围按三维球形判定，击退方向则保持在水平面内。
            delta.y = 0f;
            float horizontalDistanceSqr = delta.sqrMagnitude;
            Vector3 direction;
            if (horizontalDistanceSqr > 0.0001f)
            {
                direction = delta / Mathf.Sqrt(horizontalDistanceSqr);
            }
            else
            {
                direction = UnityEngine.Random.insideUnitSphere;
                direction.y = 0f;
                direction = direction.sqrMagnitude > 0.0001f
                    ? direction.normalized
                    : Vector3.forward;
            }

            Vector3 force = direction * forceMagnitude + Vector3.up * upwardForce;
            // 扭矩取水平切线方向，让目标向外翻滚而不是原地自转。
            Vector3 torque = Vector3.Cross(Vector3.up, direction) * torqueMagnitude;
            other.Rigidbody.FreezeForces(force, torque);
        }

        // 一次性广播本端实际眩晕到的位置；无目标时完全不发 RPC。
        BroadcastStunParticles();
    }

    // =================================================================
    // 纯视觉粒子（仅主机广播，不产生伤害 / 眩晕 / 击退）
    //
    // 不再依赖粒子 prefab：RPC 只传位置与冲击波范围参数，接收端用序列化材质数组在本端
    // new GameObject + ParticleSystem 程序化 burst。所有创建/销毁只发生在
    // RPC 接收端（单机则由主机本端直接生成），不联网生成物体。
    // 每次爆发从对应数组随机取一个非 null 材质，数量由 Inspector 配置。
    // =================================================================

    /// <summary>敌人命中粒子：主机每次成功命中敌人广播一次（单机直接本地生成）。</summary>
    private void BroadcastEnemyHitParticle(Vector3 position)
    {
        // 数量 <= 0 时完全跳过：不创建物体、不发 RPC。
        if (hitParticleCount <= 0)
            return;

        if (!HasAnyMaterial(hitParticleMaterials))
        {
            WarnMissingParticleMaterialOnce();
            return;
        }

        if (SemiFunc.IsMultiplayer() && _photonView != null)
        {
            _photonView.RPC(nameof(EnemyHitParticleRPC), RpcTarget.All, position);
            return;
        }

        SpawnEnemyHitParticleLocal(position);
    }

    [PunRPC]
    private void EnemyHitParticleRPC(Vector3 position, PhotonMessageInfo info = default(PhotonMessageInfo))
    {
        // 只接受主机广播，防止客机伪造命中视觉。
        if (!SemiFunc.MasterOnlyRPC(info))
            return;

        SpawnEnemyHitParticleLocal(position);
    }

    private void SpawnEnemyHitParticleLocal(Vector3 position)
    {
        int count = hitParticleCount;
        if (count <= 0)
            return;

        Material material = PickRandomMaterial(hitParticleMaterials);
        if (material == null)
        {
            WarnMissingParticleMaterialOnce();
            return;
        }

        MaceProceduralParticles.SpawnHit(
            position,
            material,
            count,
            GetParticleDestroyDelay(0.5f),
            hitParticleMinSize,
            hitParticleMaxSize);

        if (settings != null && settings.debugHeightLogging && !_hitVisualDiagnosed)
        {
            _hitVisualDiagnosed = true;
            Plugin.Log?.LogInfo(
                "[Mace] 首次本地命中粒子 position=" + position
                + " material=" + material.name
                + " count=" + count);
        }
    }

    /// <summary>冲击波粒子：主机在每次挥击首次特殊冲击时广播一次；范围/高度参数随 RPC 发给所有端。</summary>
    private void BroadcastShockwaveParticle(
        Vector3 position,
        float innerRadius,
        float outerRadius,
        float minHeight,
        float maxHeight)
    {
        if (shockwaveParticleCount <= 0)
            return;

        if (!HasAnyMaterial(shockwaveParticleMaterials) && !HasAnyMaterial(hitParticleMaterials))
        {
            WarnMissingParticleMaterialOnce();
            return;
        }

        if (SemiFunc.IsMultiplayer() && _photonView != null)
        {
            _photonView.RPC(
                nameof(ShockwaveParticleRPC),
                RpcTarget.All,
                position,
                innerRadius,
                outerRadius,
                minHeight,
                maxHeight);
            return;
        }

        // 单机直出：与 RPC 接收端走同一条本地生成路径。
        SpawnShockwaveParticleLocal(position, innerRadius, outerRadius, minHeight, maxHeight);
    }

    [PunRPC]
    private void ShockwaveParticleRPC(
        Vector3 position,
        float innerRadius,
        float outerRadius,
        float minHeight,
        float maxHeight,
        PhotonMessageInfo info = default(PhotonMessageInfo))
    {
        // 只接受主机广播，防止客机伪造冲击波视觉。
        if (!SemiFunc.MasterOnlyRPC(info))
            return;

        SpawnShockwaveParticleLocal(position, innerRadius, outerRadius, minHeight, maxHeight);
    }

    private void SpawnShockwaveParticleLocal(
        Vector3 position,
        float innerRadius,
        float outerRadius,
        float minHeight,
        float maxHeight)
    {
        int count = shockwaveParticleCount;
        if (count <= 0)
            return;

        Material material = ResolveShockwaveMaterial();
        if (material == null)
            return;

        MaceProceduralParticles.SpawnShockwave(
            position,
            material,
            innerRadius,
            outerRadius,
            minHeight,
            maxHeight,
            count,
            GetParticleDestroyDelay(0.8f),
            shockwaveParticleMinSize,
            shockwaveParticleMaxSize);
    }

    /// <summary>眩晕粒子：主机把实际被眩晕的其他怪位置一次性广播；空数组不发 RPC。</summary>
    private void BroadcastStunParticles()
    {
        if (stunParticleCount <= 0 || _stunParticlePositions.Count == 0)
        {
            _stunParticlePositions.Clear();
            return;
        }

        if (!HasAnyMaterial(stunParticleMaterials) && !HasAnyMaterial(hitParticleMaterials))
        {
            WarnMissingParticleMaterialOnce();
            _stunParticlePositions.Clear();
            return;
        }

        Vector3[] positions = _stunParticlePositions.ToArray();
        _stunParticlePositions.Clear();

        if (SemiFunc.IsMultiplayer() && _photonView != null)
        {
            _photonView.RPC(nameof(StunParticlesRPC), RpcTarget.All, positions);
            return;
        }

        SpawnStunParticlesLocal(positions);
    }

    [PunRPC]
    private void StunParticlesRPC(Vector3[] positions, PhotonMessageInfo info = default(PhotonMessageInfo))
    {
        if (!SemiFunc.MasterOnlyRPC(info))
            return;

        SpawnStunParticlesLocal(positions);
    }

    private void SpawnStunParticlesLocal(Vector3[] positions)
    {
        int count = stunParticleCount;
        if (count <= 0 || positions == null)
            return;

        float destroyDelay = GetParticleDestroyDelay(0.4f);
        for (int i = 0; i < positions.Length; i++)
        {
            // 每个被眩晕的敌人各算一次爆发，逐次随机取材质。
            Material material = ResolveStunMaterial();
            if (material == null)
                return;

            MaceProceduralParticles.SpawnStun(
                positions[i],
                material,
                count,
                destroyDelay,
                stunParticleMinSize,
                stunParticleMaxSize);
        }
    }

    private Material ResolveShockwaveMaterial()
    {
        Material material = PickRandomMaterial(shockwaveParticleMaterials);
        return material != null ? material : PickRandomMaterial(hitParticleMaterials);
    }

    private Material ResolveStunMaterial()
    {
        Material material = PickRandomMaterial(stunParticleMaterials);
        return material != null ? material : PickRandomMaterial(hitParticleMaterials);
    }

    /// <summary>数组中是否至少有一个非 null 材质。</summary>
    private static bool HasAnyMaterial(Material[] materials)
    {
        if (materials == null)
            return false;

        for (int i = 0; i < materials.Length; i++)
        {
            if (materials[i] != null)
                return true;
        }

        return false;
    }

    /// <summary>从数组中随机取一个非 null 材质；空数组或全 null 返回 null。</summary>
    private static Material PickRandomMaterial(Material[] materials)
    {
        if (materials == null || materials.Length == 0)
            return null;

        int validCount = 0;
        for (int i = 0; i < materials.Length; i++)
        {
            if (materials[i] != null)
                validCount++;
        }

        if (validCount == 0)
            return null;

        int pick = UnityEngine.Random.Range(0, validCount);
        for (int i = 0; i < materials.Length; i++)
        {
            if (materials[i] == null)
                continue;

            if (pick == 0)
                return materials[i];

            pick--;
        }

        return null;
    }

    /// <summary>程序化粒子 fx 根节点的销毁延时：不短于序列化配置，也不短于特效自身寿命。</summary>
    private float GetParticleDestroyDelay(float effectLifetime)
    {
        float configured = particleLifetime;
        if (!IsFinite(configured) || configured < 0.1f)
            configured = 0.1f;

        float minimum = (IsFinite(effectLifetime) && effectLifetime > 0f ? effectLifetime : 0f) + 0.25f;
        return configured > minimum ? configured : minimum;
    }

    /// <summary>粒子材质数组缺失有效项时只警告一次（受 debugHeightLogging 控制）。</summary>
    private void WarnMissingParticleMaterialOnce()
    {
        if (_missingParticleMaterialWarned || settings == null || !settings.debugHeightLogging)
            return;

        _missingParticleMaterialWarned = true;
        Plugin.Log?.LogWarning(
            "[Mace] 粒子材质数组没有有效材质：命中粒子跳过；未单独接线的冲击波/眩晕粒子也会回退 hit 数组后跳过。"
            + "请在 Item Mace 的 MaceBehaviour 上给 hitParticleMaterials 等数组指定 Assets/Mace/Material/particle*.mat。");
    }

    // =================================================================
    // 双模型切换（正常 / 损坏，替代运行时材质替换）
    // =================================================================

    /// <summary>
    /// 状态首次初始化或变化时切换正常/损坏模型。
    /// 损坏判定同时兼容主机（电量先归零）与客机（同步的 State.Broken）。
    /// </summary>
    private void UpdateBrokenModel()
    {
        // 主机 batteryLife 先归零时不一定会进入 State.Broken，客机则靠同步的 State.Broken；
        // 两者取或，保证两端都在电量耗尽时切到损坏模型。
        bool broken = (_itemMelee != null && _itemMelee.currentState == ItemMelee.State.Broken)
            || (_itemBattery != null && _itemBattery.batteryLife <= 0f);
        if (_modelStateInitialized && broken == _modelStateBroken)
            return;

        _modelStateInitialized = true;
        _modelStateBroken = broken;

        // 仅在真正切换时输出一次，不会每帧刷屏。
        if (settings != null && settings.debugHeightLogging)
        {
            string state = _itemMelee != null ? _itemMelee.currentState.ToString() : "<none>";
            string batteryLife = _itemBattery != null ? _itemBattery.batteryLife.ToString("F1") : "<none>";
            Plugin.Log?.LogInfo(
                "[Mace] 模型状态切换 broken=" + broken
                + " state=" + state
                + " batteryLife=" + batteryLife);
        }

        ApplyModelState(broken);
    }

    private void ApplyModelState(bool broken)
    {
        if (!broken)
        {
            // 正常：显示正常模型、隐藏损坏模型（各自 null 安全）。
            if (healthyModel != null)
                healthyModel.SetActive(true);

            if (brokenModel != null)
                brokenModel.SetActive(false);

            return;
        }

        // 损坏：只有损坏模型已接线时才隐藏正常模型；
        // 否则保持正常模型可见（警告一次），避免锤子凭空消失。
        if (brokenModel != null)
        {
            if (healthyModel != null)
                healthyModel.SetActive(false);

            brokenModel.SetActive(true);
            return;
        }

        WarnMissingBrokenModelOnce();

        if (healthyModel != null)
            healthyModel.SetActive(true);
    }

    /// <summary>损坏模型未接线时只警告一次（受 debugHeightLogging 控制）。</summary>
    private void WarnMissingBrokenModelOnce()
    {
        if (_missingBrokenModelWarned || settings == null || !settings.debugHeightLogging)
            return;

        _missingBrokenModelWarned = true;
        Plugin.Log?.LogWarning(
            "[Mace] brokenModel 未接线：损坏时保持 healthyModel 可见。"
            + "请在 Item Mace 的 MaceBehaviour 上指定损坏模型根节点。");
    }

    // =================================================================
    // 小工具
    // =================================================================

    private static Vector3 GetEnemyPoint(Enemy enemy)
    {
        if (enemy == null)
            return Vector3.zero;

        Transform center = enemy.CenterTransform;
        return center != null ? center.position : enemy.transform.position;
    }

    /// <summary>冲击波半径安全化：负值夹到 0，NaN/Infinity 回退到给定默认值。</summary>
    private static float SanitizeShockwaveRadius(float value, float fallback)
    {
        if (!IsFinite(value))
            return fallback;

        return value < 0f ? 0f : value;
    }

    /// <summary>冲击波高度安全化：NaN/Infinity 回退到给定默认值；负数合法（特效中心下方）。</summary>
    private static float SanitizeShockwaveHeight(float value, float fallback)
    {
        return IsFinite(value) ? value : fallback;
    }

    private static bool IsFinite(float value)
    {
        return !float.IsNaN(value) && !float.IsInfinity(value);
    }

    /// <summary>致命缺失组件：给出清晰错误并安全禁用，避免后续 NRE。</summary>
    private void Fail(string message)
    {
        _disabled = true;
        enabled = false;
        Plugin.Log?.LogError("[Mace] MaceBehaviour 初始化失败：" + message);
    }
}
