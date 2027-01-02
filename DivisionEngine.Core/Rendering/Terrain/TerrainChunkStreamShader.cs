//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Graphics;
using DivisionEngine.MathLib;

namespace DivisionEngine.Rendering.Terrain
{
    /// <summary>
    /// One heightmap chunk to bake in a GPU streaming batch.
    /// </summary>
    /// <remarks>
    /// The chunk streamer reuses one dispatch for every chunk that enters the infinite
    /// terrain's quadtree in a frame. Requests only carry what differs between chunks:
    /// where the chunk starts, how big it is in world units and where its texels go.
    /// The noise function, the terrain parameters and the chunk resolution are shared
    /// by the whole batch.
    /// </remarks>
    public struct TerrainChunkRequest
    {
        /// <summary>Chunk corner relative to the terrain position.</summary>
        public float2 chunkOrigin;

        /// <summary>World size of the chunk at its LOD level.</summary>
        public float levelSize;

        /// <summary>First texel of this chunk in the batch output buffer.</summary>
        public int outputOffset;

        /// <summary>Index of the terrain in <c>terrainMetadata</c>.</summary>
        public int terrainIndex;
    }

    /// <summary>
    /// Bakes several terrain heightmap chunks in one dispatch, for the infinite
    /// terrain's streamer.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the same height function as <see cref="TerrainBakeShader"/> (and as the
    /// CPU fallback <see cref="TerrainChunkBaker"/>), batched so a frame's worth of
    /// streamed chunks costs one dispatch and one asynchronous texture readback instead
    /// of one blocking readback per chunk. It is what lets the streamer build the
    /// infinite terrain on the GPU: fewer, higher resolution chunks stay cheap because
    /// the whole batch is dispatched together.
    /// </para>
    /// <para>
    /// The output is a 2D texture <c>stride</c> wide by <c>chunkCount * stride</c> tall,
    /// chunk-major: chunk <c>i</c> owns rows <c>[i * stride, (i + 1) * stride)</c>.
    /// A thread's Y index splits into a chunk index and a texel row. A texture (rather
    /// than a buffer) lets the host use the non-blocking <c>TextureReadback</c> path, so
    /// streaming never waits on the render queue.
    /// </para>
    /// </remarks>
    [Shader]
    public struct TerrainChunkStreamShader
    {
        /// <summary>Number of chunks in this batch.</summary>
        public int chunkCount;

        /// <summary>Texels per chunk side, excluding the 1-texel apron.</summary>
        public int resolution;

        /// <summary>Texels per stored row, including the 1-texel apron.</summary>
        public int stride;

        /// <summary>Chunks to bake, one per dispatch row block.</summary>
        [ShaderResource] public StructuredBuffer<TerrainChunkRequest> chunks;

        /// <summary>Terrain metadata (height field parameters).</summary>
        [ShaderResource] public StructuredBuffer<TerrainDTO> terrainMetadata;

        /// <summary>Chunk-major packed output texture: (height, dHdX, dHdZ, ridge01).</summary>
        [ShaderResource] public RWTexture2D<float4> output;

        /// <summary>Bakes one texel per thread.</summary>
        [Kernel(8, 8, 1)]
        public void Execute(uint3 id)
        {
            int texelX = (int)id.x;
            int chunkRow = (int)id.y;
            int chunkIndex = chunkRow / stride;
            int row = chunkRow - chunkIndex * stride;
            if (chunkIndex >= chunkCount || texelX >= stride || row >= stride) return;

            TerrainChunkRequest request = chunks[chunkIndex];
            TerrainDTO meta = terrainMetadata[request.terrainIndex];

            // Texels -1..resolution are stored (the 1-texel apron lets the sampler read
            // the neighbour chunk without a branch at the seam), exactly like the single
            // chunk bake shader and the CPU baker.
            float invResolution = 1.0f / math.max(resolution - 1, 1);
            float2 local = request.chunkOrigin
                + new float2(texelX - 1, row - 1) * invResolution * request.levelSize;
            float2 worldXZ = local + new float2(meta.position.x, meta.position.z);

            float ridge;
            float erosion;
            float texelWorldSize = request.levelSize / math.max(resolution - 1, 1);
            float4 terrainSample = TerrainRendering.HeightmapLod(worldXZ, meta, texelWorldSize,
                out ridge, out erosion);

            output[new uint2((uint)texelX, (uint)chunkRow)] = terrainSample;
        }
    }
}
