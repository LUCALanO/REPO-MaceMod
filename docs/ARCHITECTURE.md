# 架构说明

## 总览

Mace 没有重新实现一套近战武器状态机，而是复用原版大锤结构：

- `ItemMelee`：挥动、命中框时机、音效与损坏状态。
- `HurtCollider`：对单个敌人的伤害、眩晕与击退。
- `ItemBattery`：十格电量显示与充电。

模组添加一个运行时组件和两个 Harmony 补丁类。

## 运行时组件

### `MaceBehaviour`

挂在 `Item Mace` prefab 根节点，与 `PhotonView` 同物体。

职责：

- 缓存原版组件，并提供补丁查询用的实例注册表。
- 本地玩家持有武器时，记录腾空最高点和下方可落脚地面。
- 客机向主机上报高度。
- 计算并锁定一次连续挥动中首个敌人命中的伤害。
- 一次连续挥动只扣一次电。
- 通过主机广播 RPC 触发本地视觉。
- 电量归零时切换正常/损坏模型根节点。

组件不自己维护挥动状态机，只观察 `ItemMelee` 已经发出的状态变化。

### `MaceProceduralParticles`

运行时创建短寿命 `ParticleSystem`。不创建联网物体，也不添加 Collider、Rigidbody 或伤害组件。

## Harmony 补丁

### `MaceEnemyHurtPatch`

包装私有方法 `HurtCollider.EnemyHurt(Enemy)`：

1. 主机向 `MaceBehaviour` 获取本次挥击锁定的伤害。
2. 临时覆盖原版 `HurtCollider` 的伤害、眩晕和击退字段。
3. 原版方法正常执行。
4. 无论原方法是否抛异常，字段都会恢复。
5. 只有真正命中才回调 `MaceBehaviour` 处理扣电、音效和视觉。

伤害、眩晕和击退始终走游戏原有战斗流程。

### `MeleeStatePatch`

观察 `ItemMelee.StateSetRPC` 的状态变化。原版控制器在一次连续挥动中会多次进入 `Swinging`，模组把时间接近的状态重入归为同一次挥动会话；只有真正的新会话才会重新扣电或锁定伤害。

## 伤害模型

### 摔落高度

有效落差基于本地玩家本次腾空的最高点和下方最近的可落脚地面。敌人碰撞体被排除在地面检测之外，武器位置完全不参与，因此抓取距离升级不会制造虚假高度。

### 曲线

`MaceBalance.ComputeDamage` 使用：

- `deadHeight` 以下为固定基础伤害。
- 超过基准高度后按每米线性增伤。
- 达到 `kneeDamage` 后使用更慢的斜率。

### 能量

一次挥动中首个成功命中计算：

```text
costDamage = min(nominalDamage, 目标命中前剩余 HP)
```

这样溢出伤害不会触发重击档扣电。重击阈值使用严格大于判断，扣电始终在主机执行。

## 联机

- 物品使用自身已有的 `PhotonView`。
- 客机向 MasterClient 上报本地摔落高度。
- 主机短暂缓存远程高度，并校验上报者当前确实抓取该物品。
- 伤害、能量、眩晕、击退和冲击波由主机权威结算。
- 音效与粒子 RPC 仅用于表现，只接受来自主机的数据包。

## 内容资产

Unity 内容包与本仓库分离，包含 Mace 的 prefab、模型、材质、音频和 REPOLib 注册资产。这些资产不在本仓库中。要重建可玩包，需要使用 REPO Project Patcher 和 REPOLib-SDK 制作 Unity 内容，再把编译好的插件 DLL 与 `.repobundle` 放在一起。
