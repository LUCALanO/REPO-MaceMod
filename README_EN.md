# R.E.P.O. Mace Mod — Source Code

[简体中文](README.md) | English

This repository contains the C# plugin source for the Mace melee weapon mod for
R.E.P.O. The current source release is **1.0.1**. It is a source-only
repository: it does **not** include the playable mod package, Unity assets,
prefabs, models, textures, audio or a `.repobundle`.

## What is included

- `Plugin.cs` — BepInEx entry point, configuration and isolated Harmony patching.
- `MaceBehaviour.cs` — weapon runtime: fall-height tracking, damage, energy,
  network authority and procedural visuals.
- `MaceBalance.cs` — pure damage-curve and energy-cost calculations.
- `MaceSettings.cs` — gameplay/serializable settings definition.
- `MaceProceduralParticles.cs` — runtime-created particle effects.
- `MaceHitDiagnostics.cs` — optional `[MaceHit]` diagnostic logging.
- `MaceTargetClearance.cs` — airborne-target clearance calculation.
- `MaceEnemyHurtPatch.cs` — per-hit damage, stun and knockback hook.
- `MeleeStatePatch.cs` — continuous-swing session tracking.
- `Mace.csproj` — build project.

The public mod package is distributed separately. Its models, audio, prefabs and
other runtime assets are not part of this repository and are not licensed under
this repository's GPL-3.0 license.

## Requirements

- R.E.P.O. v0.5.x
- .NET SDK 9.x (tested with 9.0.317)
- REPOLib 4.5.x runtime DLL
- BepInEx 5.4.x
- A local R.E.P.O. installation with the managed game assemblies

See [BUILDING.md](BUILDING.md) for the build setup.

## Design overview

- The mod reuses the vanilla `ItemMelee`, `HurtCollider` and `ItemBattery`
  components instead of replacing the melee weapon system.
- Damage and energy are host-authoritative.
- Fall damage is based on the player's airborne peak and the walkable ground
  below, not the weapon's position.
- Airborne targets have their lowest solid collider clearance deducted before
  fall damage is calculated; normal grounded targets are unchanged.
- The damage curve has two knees at 250 and 450 damage, with progressively
  slower growth after each.
- Energy cost is capped by the target's remaining HP to avoid overkill charging.
- Continuous swing state re-entry does not charge energy twice.
- Visual effects are created procedurally at runtime and do not spawn network
  objects.

More detail is in [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).

## Configuration

The plugin creates `BepInEx/config/Luca.Mace.cfg` on first launch.

```ini
[General]
BaseDamage = 100
EnableHeavyCost = true

[Diagnostics]
EnableDetailedHitLogging = false
```

`BaseDamage` is clamped to 50–150. `EnableHeavyCost` controls whether high-damage
hits use the heavy energy cost; the current heavy cost is 3 bars. Detailed
logging is intended for bug reports.

## Assets and attribution

The distributed mod uses the **Minecraft Mace - Sapixcraft** model by **Sapix**,
licensed under CC BY 4.0. The model is not included here. Minecraft and R.E.P.O.
audio and other game assets are also not included and are not covered by the
GPL-3.0 license.

This is an unofficial fan project and is not affiliated with Mojang, Microsoft
or the R.E.P.O. development team.

## AI-assisted development

The C# implementation in this repository was generated entirely by AI: mostly
DeepSeek, with a smaller portion by Kimi-k3.1pro. The project's design direction,
overall framework and Unity setup/configuration were handled by the mod author.

## License

Source code in this repository is licensed under the
[GNU General Public License v3.0](LICENSE). Third-party dependencies and
external runtime assets keep their own licenses; see
[THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
