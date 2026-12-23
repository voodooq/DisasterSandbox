using System;
using System.Collections.Generic;
using Godot;

namespace Engine.Presentation.World;

/// <summary>
/// 运行时 .glb 网格自动提取器：
/// 1. 递归合并 .glb 场景树内所有子网格（如车身 + 四个车轮），保留原始贴图材质；
/// 2. 自动计算合并后真实全局包围盒底面 minY，并将全部顶点向上平移 -minY 对齐至 Y=0，
///    确保后续任意 scale 缩放放置于地形高度时严格等效于 -minY * scale 补偿，绝不悬空或埋地。
/// </summary>
public static class GlbMeshExtractor
{
	private static readonly Dictionary<string, ArrayMesh?> Cache = new();

	public static ArrayMesh? ExtractMergedMesh(string resPath)
	{
		if (Cache.TryGetValue(resPath, out var cached))
			return cached;

		if (!ResourceLoader.Exists(resPath))
		{
			Cache[resPath] = null;
			return null;
		}

		var scene = ResourceLoader.Load<PackedScene>(resPath);
		if (scene == null)
		{
			Cache[resPath] = null;
			return null;
		}

		Node? root = scene.Instantiate();
		if (root == null)
		{
			Cache[resPath] = null;
			return null;
		}

		// 第一步：收集所有经过局部 Transform 变换后的子表面并测定真实全局 minY
		var surfaces = new List<(ArrayMesh Mesh, Material? Mat)>();
		float globalMinY = float.MaxValue;
		CollectSurfacesRecursive(root, Transform3D.Identity, surfaces, ref globalMinY);
		root.Free();

		if (surfaces.Count == 0)
		{
			Cache[resPath] = null;
			return null;
		}

		// 第二步：按 -globalMinY 将模型底面精准归零到 Y=0，再提交到同一个 ArrayMesh
		float yShift = float.IsFinite(globalMinY) ? -globalMinY : 0f;
		var merged = new ArrayMesh();

		for (int i = 0; i < surfaces.Count; i++)
		{
			var (surfMesh, mat) = surfaces[i];
			var mdt = new MeshDataTool();
			if (mdt.CreateFromSurface(surfMesh, 0) != Error.Ok) continue;

			if (MathF.Abs(yShift) > 0.0001f)
			{
				for (int v = 0; v < mdt.GetVertexCount(); v++)
				{
					Vector3 p = mdt.GetVertex(v);
					p.Y += yShift;
					mdt.SetVertex(v, p);
				}
			}

			var shifted = new ArrayMesh();
			mdt.CommitToSurface(shifted);

			var finalSt = new SurfaceTool();
			finalSt.CreateFrom(shifted, 0);
			if (mat != null) finalSt.SetMaterial(mat);
			finalSt.Commit(merged);
		}

		ArrayMesh? result = merged.GetSurfaceCount() > 0 ? merged : null;
		Cache[resPath] = result;
		return result;
	}

	private static void CollectSurfacesRecursive(
		Node node,
		Transform3D parentTransform,
		List<(ArrayMesh Mesh, Material? Mat)> surfaces,
		ref float globalMinY)
	{
		Transform3D local = node is Node3D n3d ? parentTransform * n3d.Transform : parentTransform;

		if (node is MeshInstance3D mi && mi.Mesh != null)
		{
			Mesh srcMesh = mi.Mesh;
			int surfaceCount = srcMesh.GetSurfaceCount();
			for (int s = 0; s < surfaceCount; s++)
			{
				var st = new SurfaceTool();
				st.CreateFrom(srcMesh, s);
				var tmpMesh = st.Commit();

				var mdt = new MeshDataTool();
				if (mdt.CreateFromSurface(tmpMesh, 0) == Error.Ok)
				{
					Basis normalBasis = local.Basis.Inverse().Transposed();
					for (int v = 0; v < mdt.GetVertexCount(); v++)
					{
						Vector3 pos = local * mdt.GetVertex(v);
						if (pos.Y < globalMinY) globalMinY = pos.Y;
						mdt.SetVertex(v, pos);
						mdt.SetVertexNormal(v, (normalBasis * mdt.GetVertexNormal(v)).Normalized());
					}

					var transformed = new ArrayMesh();
					mdt.CommitToSurface(transformed);
					Material? mat = mi.GetActiveMaterial(s) ?? srcMesh.SurfaceGetMaterial(s);
					surfaces.Add((transformed, mat));
				}
			}
		}

		foreach (Node child in node.GetChildren())
			CollectSurfacesRecursive(child, local, surfaces, ref globalMinY);
	}
}
