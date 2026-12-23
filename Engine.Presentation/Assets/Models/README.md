# 可选第三方 3D 模型皮肤包目录（Kenney CC0 免费资产）

本仓库仅包含纯开发源码，不包含任何第三方 3D `.glb` 模型与贴图文件。

> **零资产开箱即可运行**：即使本目录留空，项目也会自动启用内置的 **4 通道拟人低模 Shader 与程序化建筑/载具兜底渲染**，按 **F5** 即可正常游玩。

如果你希望升级为高质感 Low-Poly 拟人、城市建筑与多载具外观，请从 [Kenney 官网](https://kenney.nl/assets) 免费下载以下 4 套 **CC0（可自由商用）** 资产包，将包内 `Models/GLB format/` 下的 `.glb` 与 `Textures/` 文件夹分别复制到对应子目录即可（无需手动配置，启动时 `GlbMeshExtractor` 会自动归一化脚底贴地提取）：

| 子目录 | 推荐下载资产包 | 所需典型 `.glb` 文件（连同 `Textures/` 目录） |
| :--- | :--- | :--- |
| `Characters/` | **Kenney Mini Characters 1** | `character-male-a~f.glb`、`character-female-a~f.glb`、`character-worker.glb`、`character-soldier.glb`、`character-zombie.glb` |
| `Cars/` | **Kenney Car Kit** | `sedan.glb`、`van.glb`、`firetruck.glb`、`suv.glb` |
| `CityCommercial/` | **Kenney City Kit (Commercial)** | `building-skyscraper-a~e.glb`、`building-a~h.glb` |
| `CitySuburban/` | **Kenney City Kit (Suburban)** | `building-type-a~h.glb`、`tree-large.glb`、`tree-small.glb` |
