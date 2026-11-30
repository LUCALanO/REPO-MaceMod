# 构建 Mace

## 前置条件

- 已在本机安装 R.E.P.O. v0.5.x。
- .NET SDK 9.x。
- 已安装 BepInEx 5.4.x，或存在可用的 r2modman profile。
- REPOLib 4.5.x，包括运行时 `REPOLib.dll`。
- R.E.P.O. 安装目录下的 Managed 游戏程序集。

本仓库不分发任何游戏文件或第三方二进制。

## 配置本地路径

把 `Directory.Repo.props.example` 复制为 `Directory.Repo.props`，然后填写占位路径：

```xml
<Project>
  <PropertyGroup>
    <GameDirectory>PATH_TO_REPO_INSTALL</GameDirectory>
    <RepoLibDirectory>PATH_TO_FOLDER_CONTAINING_REPOLib.dll</RepoLibDirectory>
    <ProfileName>YOUR_PROFILE_NAME</ProfileName>
    <BepInExDirectory>PATH_TO_BEPINEX_FOLDER</BepInExDirectory>
  </PropertyGroup>
</Project>
```

`Directory.Repo.props` 包含本机路径，已被 `.gitignore` 排除，不要提交。

## 构建

```text
dotnet build Mace.csproj -c Release
```

输出文件：

```text
bin/Release/netstandard2.1/Mace.dll
```

Linkoid 构建 SDK 可能还会根据 `BepInExDirectory` 自动部署 DLL。如果只想编译，请先确认输出目录和部署目标。

## 重建内容包

插件依赖一个 Unity/REPOLib 内容包来注册 Mace 物品、prefab、模型、材质和音频。这些资产有意不包含在本仓库中。最终的 `.repobundle` 需要使用 REPO Project Patcher 和 REPOLib-SDK 单独制作，预期结构见 `docs/ARCHITECTURE.md`。

## 说明

- 构建时会对 `Assembly-CSharp` 执行 Publicize，以便访问游戏内部成员。
- `EnableGameReferences` 根据 `GameDirectory` 解析 Managed 游戏程序集。
- 项目通过 `RepoLibDirectory` 引用本地 REPOLib DLL，不随仓库附带 REPOLib 二进制。
