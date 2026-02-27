using System.Collections.Generic;
using System.Runtime.InteropServices;
using Seb.Types;
using UnityEngine;
using UnityEngine.Rendering;

namespace Seb.Vis.Internal
{
	// Base class for drawing instanced meshes
	public class InstancedDrawer<T> : Drawer<T> where T : struct
	{
		static readonly int instanceDataID = Shader.PropertyToID("InstanceData");
		static readonly int instanceOffsetID = Shader.PropertyToID("InstanceOffset");
		static readonly int transformOffsetID = Shader.PropertyToID("LayerOffset");
		static readonly int transformScaleID = Shader.PropertyToID("LayerScale");
		static readonly int screenSpaceID = Shader.PropertyToID("useScreenSpace");

		// Other stuff
		protected readonly Pool<DrawMaterial> materialPool;
		protected readonly Mesh mesh;
		protected readonly Shader shader;

		// State
		protected int groupIndex;

		bool hasSetDataThisFrame;

		// Buffers
		protected ComputeBuffer instanceBuf;

		// WebGL-compatible: store counts per layer instead of args buffer
		private List<int> layerCounts = new();
		private List<int> layerStartIndices = new();

		public InstancedDrawer(Mesh mesh, Shader shader)
		{
			this.mesh = mesh;
			this.shader = shader;
			materialPool = new Pool<DrawMaterial>(() => new DrawMaterial(shader));
		}

		protected override void InitFrame()
		{
			materialPool.ReturnAll();
			groupIndex = 0;
			hasSetDataThisFrame = false;
			layerCounts.Clear();
			layerStartIndices.Clear();
		}

		protected override void DrawLayer(CommandBuffer cmd, int startIndex, int count, Draw.LayerInfo layerInfo)
		{
			if (allDrawData == null || allDrawData.Count == 0) return;

			if (!hasSetDataThisFrame)
			{
				CreateStructuredBuffer(ref instanceBuf, allDrawData);
				hasSetDataThisFrame = true;
			}

			if (count <= 0)
			{
				groupIndex++;
				return;
			}

			Material mat = materialPool.GetNextAvailableOrCreate().material;
			mat.SetBuffer(instanceDataID, instanceBuf);
			mat.SetInt(instanceOffsetID, startIndex);
			mat.SetVector(transformOffsetID, layerInfo.offset);
			mat.SetFloat(transformScaleID, layerInfo.scale);
			mat.SetInt(screenSpaceID, layerInfo.useScreenSpace ? 1 : 0);

			// WebGL-compatible: use DrawMeshInstanced with dummy matrices
			// The actual instance data is passed via the compute buffer above;
			// we just need (count) draw calls — matrices are ignored by the shader.
			const int maxPerBatch = 1023; // Unity's DrawMeshInstanced limit
			int remaining = count;
			int offset = 0;

			// Pre-build a reusable identity matrix array
			Matrix4x4[] matrices = GetMatrices(Mathf.Min(remaining, maxPerBatch));

			while (remaining > 0)
			{
				int batchCount = Mathf.Min(remaining, maxPerBatch);
				if (batchCount != matrices.Length)
					matrices = GetMatrices(batchCount);

				// Adjust the instance offset for this batch inside the shader
				mat.SetInt(instanceOffsetID, startIndex + offset);
				cmd.DrawMeshInstanced(mesh, 0, mat, 0, matrices, batchCount);

				remaining -= batchCount;
				offset += batchCount;
			}

			groupIndex++;
		}

		// Returns an array of identity matrices of the requested size (cached to avoid GC pressure)
		static readonly Dictionary<int, Matrix4x4[]> matrixCache = new();
		static Matrix4x4[] GetMatrices(int count)
		{
			if (!matrixCache.TryGetValue(count, out Matrix4x4[] arr))
			{
				arr = new Matrix4x4[count];
				for (int i = 0; i < count; i++)
					arr[i] = Matrix4x4.identity;
				matrixCache[count] = arr;
			}
			return arr;
		}

		public override void Release()
		{
			base.Release();
			ReleaseBuffer(instanceBuf);

			materialPool.ReturnAll();
			while (materialPool.HasAvailable())
			{
				Material mat = materialPool.PurgeNextAvailable().material;
				if (Application.isPlaying) Object.Destroy(mat);
				else Object.DestroyImmediate(mat);
			}
		}

		static void CreateStructuredBuffer(ref ComputeBuffer buffer, List<T> data)
		{
			if (data == null || data.Count == 0) return;

			int stride = GetStride();
			bool createNewBuffer = buffer == null || !buffer.IsValid() || buffer.count != data.Count || buffer.stride != stride;
			if (createNewBuffer)
			{
				ReleaseBuffer(buffer);
				buffer = new ComputeBuffer(data.Count, stride);
			}
			buffer.SetData(data);
		}

		static void ReleaseBuffer(ComputeBuffer buffer)
		{
			if (buffer != null) buffer.Release();
		}

		static int GetStride() => Marshal.SizeOf(typeof(T));

		public class DrawMaterial
		{
			public Material material;

			public DrawMaterial()
			{
				material = null;
			}

			public DrawMaterial(Shader shader)
			{
				material = new Material(shader);
				material.enableInstancing = true;
			}
		}
	}
}
