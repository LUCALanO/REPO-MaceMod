# R.E.P.O. 重锤模组 — 源码

[English](README_EN.md) | 简体中文

本仓库只包含用于 R.E.P.O. 的近战武器 **Mace / 重锤** 的 C# 插件源码。当前源码对应 **1.0.1**。这里是纯源码仓库，**不包含**可玩的模组包、Unity 资产、prefab、模型、贴图、音频或 `.repobundle`。

## 包含内容

- `Plugin.cs`：BepInEx 入口、玩家配置和按类隔离的 Harmony 注册。
- `MaceBehaviour.cs`：武器运行时，包括高度采样、伤害、能量、主机权威和程序化视觉。
- `MaceBalance.cs`：纯函数形式的伤害曲线与能量消耗计算。
- `MaceSettings.cs`：Unity Inspector 可编辑的数值配置定义。
- `MaceProceduralParticles.cs`：运行时生成的一次性粒子效果。
- `MaceHitDiagnostics.cs`：可选的 `[MaceHit]` 详细命中日志。
- `MaceTargetClearance.cs`：计算空中目标最低实心碰撞体的离地净空。
- `MaceEnemyHurtPatch.cs`：每次命中时的伤害、眩晕与击退补丁。
- `MeleeStatePatch.cs`：连续挥动会话识别，避免重复扣电。
- `Mace.csproj`：构建项目。

公开模组包单独发布。模型、音频、prefab 和其他运行资源不在本仓库内，也不受本仓库 GPL-3.0 许可证覆盖。

## 环境要求

- R.E.P.O. v0.5.x
- .NET SDK 9.x（已验证 9.0.317）
- REPOLib 4.5.x 运行时 DLL
- BepInEx 5.4.x
- 本机安装的 R.E.P.O. 及其 Managed 程序集

构建方法见 [BUILDING.md](BUILDING.md)。

## 设计概要

- 复用原版 `ItemMelee`、`HurtCollider` 和 `ItemBattery`，没有重写近战武器状态机。
- 伤害与能量由主机权威结算。
- 摔落伤害基于玩家本次腾空的最高点和下方可落脚地面，不读取武器位置。
- 空中目标会扣除其最低实心碰撞体到支撑面的净空；普通地面目标不受影响。
- 伤害曲线有两个拐点：250 和 450 伤害，之后增长逐级放缓。
- 能量扣费按目标剩余血量封顶，避免溢出伤害触发更高档扣电。
- 连续挥动的状态重入不会重复扣电。
- 粒子在本地运行时生成，不创建联网物体。

更详细的职责划分见 [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md)。

## 玩家配置

首次启动会生成 `BepInEx/config/Luca.Mace.cfg`：

```ini
[General]
BaseDamage = 100
EnableHeavyCost = true

[Diagnostics]
EnableDetailedHitLogging = false
```

- `BaseDamage`：运行时基础伤害，限制在 50～150。
- `EnableHeavyCost`：是否启用高伤害多格扣电；当前默认重击消耗 3 格。
- `EnableDetailedHitLogging`：是否输出详细命中诊断，默认关闭。

## 素材与署名

公开模组包使用的模型为 **Minecraft Mace - Sapixcraft**，作者 **Sapix**，采用 CC BY 4.0 授权。该模型不在本仓库中。Minecraft、R.E.P.O. 的音频和其他游戏素材同样不在本仓库中，也不受 GPL-3.0 许可证覆盖。

本项目是非官方粉丝作品，与 Mojang、Microsoft 或 R.E.P.O. 开发团队无隶属关系。

## AI 参与说明

本项目全部 C# 代码由 AI 生成：大部分使用 DeepSeek，少量使用 Kimi-k3.1pro。项目的设计思路、整体框架与 Unity 配置操作由作者本人负责。

## 许可证

本仓库的源代码采用 [GNU General Public License v3.0](LICENSE)（GPL-3.0）。第三方依赖和外部运行资源遵循各自许可证，详见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)。
