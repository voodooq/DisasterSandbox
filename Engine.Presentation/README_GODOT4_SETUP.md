# Godot 4 (.NET) 千人拟人化渲染套件接入指南

本渲染模块包含以下三个核心代码文件：

- `Core.Simulation/Agents/AppearanceGene.cs`：确定性外观基因（8 档自然肤色、4 种年龄/体型、6 种发色、12 种市民衣色 + 4 种职业制服、动态配饰掩码）。
- `Engine.Presentation/Shaders/humanoid_crowd_4ch.gdshader`：4 通道顶点色换肤/换装 + 僵尸灰绿肤色平滑偏移 + GPU 步态摆动 Shader。
- `Engine.Presentation/Scripts/CrowdMultiMeshRenderer.cs`：单次 Draw Call 渲染 1,000–3,000 名拟人角色的 `MultiMeshInstance3D` 控制器，自带背包/口罩按需对象池与程序化兜底低模。

## 在 Godot 4.3+ (.NET 版) 中的 4 步接入

1. 在 Godot 4 (.NET) 中新建或打开 `Engine.Presentation` 项目，在 `.csproj` 里添加对 `../Core.Simulation/Core.Simulation.csproj` 的 `<ProjectReference>`。
2. 在主 3D 场景中新建一个 `Node3D`，挂载脚本 `Engine.Presentation/Scripts/CrowdMultiMeshRenderer.cs`。
3. 在 Inspector 面板把 `CrowdShader` 指向 `Engine.Presentation/Shaders/humanoid_crowd_4ch.gdshader`（`CustomHumanoidMesh` 留空即可自动使用内置 4 通道拟人低模，后期导入 KayKit/Kenney `.glb` 后拖入即可无缝替换）。
4. 在主场景的 `_Process(double delta)` 中每帧推进 `engine.Step((float)delta)` 后，调用：

```csharp
_crowdRenderer.SyncFromSimulation(_engine.Agents, _appearanceGenes, (float)delta);
```
