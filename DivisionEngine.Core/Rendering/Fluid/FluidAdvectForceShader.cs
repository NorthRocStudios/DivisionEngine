//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Graphics;
using DivisionEngine.MathLib;
using DivisionEngine.Rendering.ShaderUtilities;

namespace DivisionEngine.Rendering.Fluid
{
    /// <summary>
    /// Velocity step: semi-Lagrangian self-advection, ambient wind and deterministic
    /// gusts, temperature buoyancy, emitter momentum/radial bursts, vorticity
    /// confinement, damping, and absorbing ground/terrain/analytic-collider constraints.
    /// Collocated cell-centred storage; projection follows in separate kernels.
    /// </summary>
    [Shader]
    public struct FluidAdvectForceShader
    {
        public int resolution;
        public float dt;
        public float simTime;
        public int seed;
        public int emitterCount;
        public int colliderCount;
        public int groundCollision;
        public int collidersEnabled;
        public float3 boxMin;
        public float3 boxSize;
        public float buoyancy;
        public float3 wind;
        public float windGust;
        public float turbulence;
        public float vorticity;
        public float damping;

        [ShaderResource] public Texture3D<float4> velocityRead;
        [ShaderResource] public Texture3D<float4> scalarRead;
        [ShaderResource] public StructuredBuffer<FluidEmitterDTO> emitters;
        [ShaderResource] public StructuredBuffer<FluidColliderDTO> colliders;
        [ShaderResource] public StructuredBuffer<float4> floorField;
        [ShaderResource] public RWTexture3D<float4> velocityWrite;

        private float3 WorldPos(int3 cell)
        {
            float invN = 1f / (float)resolution;
            return boxMin + new float3((cell.x + 0.5f) * invN * boxSize.x,
                (cell.y + 0.5f) * invN * boxSize.y,
                (cell.z + 0.5f) * invN * boxSize.z);
        }

        private float3 ClampVolumeUvw(float3 pos)
        {
            float invN = 1f / (float)resolution;
            float ux = ((pos.x - boxMin.x) / boxSize.x);
            float uy = ((pos.y - boxMin.y) / boxSize.y);
            float uz = ((pos.z - boxMin.z) / boxSize.z);
            return new float3(math.clamp(ux, 0.5f * invN, 1f - 0.5f * invN),
                math.clamp(uy, 0.5f * invN, 1f - 0.5f * invN),
                math.clamp(uz, 0.5f * invN, 1f - 0.5f * invN));
        }

        private bool InsideVolume(float3 pos)
        {
            return pos.x >= boxMin.x && pos.y >= boxMin.y && pos.z >= boxMin.z &&
                pos.x <= boxMin.x + boxSize.x &&
                pos.y <= boxMin.y + boxSize.y &&
                pos.z <= boxMin.z + boxSize.z;
        }

        private float3 SampleVelocity(float3 pos)
        {
            return velocityRead.SampleLevel(ClampVolumeUvw(pos), 0f).xyz;
        }

        private float4 SampleScalar(float3 pos)
        {
            return scalarRead.SampleLevel(ClampVolumeUvw(pos), 0f);
        }

        private float FloorAt(float3 pos)
        {
            float invN = 1f / (float)resolution;
            int ix = math.clamp((int)math.floor((pos.x - boxMin.x) / boxSize.x * resolution), 0, resolution - 1);
            int iz = math.clamp((int)math.floor((pos.z - boxMin.z) / boxSize.z * resolution), 0, resolution - 1);
            return floorField[iz * resolution + ix].x;
        }

        private float ColliderDistance(int index, float3 pos)
        {
            FluidColliderDTO c = colliders[index];
            float3 local = ShaderMath.InverseRotateVector(pos - c.positionRadius.xyz, c.rotation);
            float shape = c.halfExtentsShape.w;
            if (shape < 0.5f)
            {
                return math.length(local) - math.max(c.positionRadius.w, 0.0001f);
            }
            if (shape < 1.5f)
            {
                float3 he = new float3(math.max(c.halfExtentsShape.x, 0.0001f),
                    math.max(c.halfExtentsShape.y, 0.0001f),
                    math.max(c.halfExtentsShape.z, 0.0001f));
                float qx = math.abs(local.x) - he.x;
                float qy = math.abs(local.y) - he.y;
                float qz = math.abs(local.z) - he.z;
                float outside = math.length(new float3(math.max(qx, 0f), math.max(qy, 0f), math.max(qz, 0f)));
                float inside = math.min(math.max(qx, math.max(qy, qz)), 0f);
                return outside + inside;
            }
            if (shape < 2.5f)
            {
                float halfHeight = math.max(c.halfExtentsShape.y, 0f);
                float clampedY = math.clamp(local.y, -halfHeight, halfHeight);
                float3 diff = new float3(local.x, local.y - clampedY, local.z);
                return math.length(diff) - math.max(c.positionRadius.w, 0.0001f);
            }
            // Plane: the rotated local +Y normal points into the empty half-space.
            return local.y;
        }

        private bool ColliderBlocked(float3 pos, float margin)
        {
            for (int i = 0; i < colliderCount; i++)
            {
                FluidColliderDTO c = colliders[i];
                if (c.halfExtentsShape.w < 0f) continue;
                if (ColliderDistance(i, pos) < margin) return true;
            }
            return false;
        }

        private bool EmitterActive(int index)
        {
            FluidEmitterDTO em = emitters[index];
            float start = em.timing.x;
            float duration = em.timing.y;
            if (em.timing.z < 0.5f) return false;
            if (simTime + 0.00001f < start) return false;
            if (duration > 0f && simTime >= start + duration) return false;
            return true;
        }

        private float EmitterWeight(int index, float3 pos)
        {
            FluidEmitterDTO em = emitters[index];
            float3 local = ShaderMath.InverseRotateVector(pos - em.positionRadius.xyz, em.rotation);
            if (em.halfExtentsShape.w < 0.5f)
            {
                float radius = math.max(em.positionRadius.w, 0.0001f);
                float edge = math.max(radius * 0.35f, 0.0001f);
                return math.saturate((radius - math.length(local)) / edge);
            }
            float hx = math.max(em.halfExtentsShape.x, 0.0001f);
            float hy = math.max(em.halfExtentsShape.y, 0.0001f);
            float hz = math.max(em.halfExtentsShape.z, 0.0001f);
            float m = math.max(math.abs(local.x) / hx, math.max(math.abs(local.y) / hy, math.abs(local.z) / hz));
            return math.saturate((1f - m) * 3f);
        }

        private float3 CurlAt(float3 pos, float h)
        {
            float3 px1 = SampleVelocity(pos + new float3(h, 0f, 0f));
            float3 px0 = SampleVelocity(pos - new float3(h, 0f, 0f));
            float3 py1 = SampleVelocity(pos + new float3(0f, h, 0f));
            float3 py0 = SampleVelocity(pos - new float3(0f, h, 0f));
            float3 pz1 = SampleVelocity(pos + new float3(0f, 0f, h));
            float3 pz0 = SampleVelocity(pos - new float3(0f, 0f, h));
            float inv2h = 0.5f / h;
            return new float3(
                (pz1.y - pz0.y - (py1.z - py0.z)) * inv2h,
                (px1.z - px0.z - (pz1.x - pz0.x)) * inv2h,
                (py1.x - py0.x - (px1.y - px0.y)) * inv2h);
        }

        private void AddVorticity(float3 pos, float h, ref float3 velocity)
        {
            float3 c0 = CurlAt(pos, h);
            float m0 = math.length(c0);
            if (m0 < 0.0001f) return;
            float3 cx = CurlAt(pos + new float3(h, 0f, 0f), h);
            float3 cy = CurlAt(pos + new float3(0f, h, 0f), h);
            float3 cz = CurlAt(pos + new float3(0f, 0f, h), h);
            float3 grad = new float3((math.length(cx) - m0) / h,
                (math.length(cy) - m0) / h,
                (math.length(cz) - m0) / h);
            float gl = math.length(grad);
            if (gl < 0.0001f) return;
            float3 n = grad / gl;
            velocity += math.cross(n, c0) * (vorticity * h * 35f * dt);
        }

        [Kernel(4, 4, 4)]
        public void Execute(uint3 id)
        {
            int x = (int)id.x;
            int y = (int)id.y;
            int z = (int)id.z;
            if (x >= resolution || y >= resolution || z >= resolution) return;
            int3 cell = new int3(x, y, z);
            float3 pos = WorldPos(cell);
            float3 cellSize = boxSize / (float)resolution;
            float h = math.min(cellSize.x, math.min(cellSize.y, cellSize.z));
            float floorY = FloorAt(pos);

            if (groundCollision != 0 && pos.y < floorY)
            {
                velocityWrite[cell] = new float4(0f, 0f, 0f, 0f);
                return;
            }
            if (collidersEnabled != 0 && ColliderBlocked(pos, h * 0.45f))
            {
                velocityWrite[cell] = new float4(0f, 0f, 0f, 0f);
                return;
            }

            float3 velocity = SampleVelocity(pos);
            float3 back = pos - velocity * dt;
            float3 advected = new float3(0f, 0f, 0f);
            if (InsideVolume(back))
            {
                advected = SampleVelocity(back);
            }
            velocity = advected;

            // Ambient wind with deterministic gust modulation. Relax toward the target
            // rather than adding acceleration so a steady breeze does not blow smoke away.
            float gust = math.sin(simTime * 0.73f + (float)seed * 0.37f + pos.x * 0.11f) * 0.6f
                + math.sin(simTime * 1.91f + pos.z * 0.17f + (float)seed * 0.11f) * 0.4f;
            // Height-varying lateral swirl turns the plume into asymmetric billows.
            float swirlX = math.sin(pos.y * 1.15f + simTime * 0.9f + (float)seed * 0.21f) * 0.45f;
            float swirlZ = math.cos(pos.y * 0.95f + simTime * 0.75f + (float)seed * 0.13f) * 0.4f;
            float3 windTarget = wind * (1f + windGust * gust)
                + new float3(swirlX, 0f, swirlZ) * math.saturate(windGust);
            float windResponse = math.saturate(dt * 0.9f);
            velocity.x = math.lerp(velocity.x, windTarget.x, windResponse);
            velocity.z = math.lerp(velocity.z, windTarget.z, windResponse);

            float4 scalar = SampleScalar(pos);
            velocity.y += buoyancy * math.saturate(scalar.y) * dt;

            float smokePresence = math.saturate(scalar.x * 1.4f + scalar.y * 1.0f);
            if (turbulence > 0f && smokePresence > 0.01f)
            {
                float3 turb = new float3(
                    math.sin(pos.y * 1.9f + simTime * 1.35f + (float)seed * 0.31f) * math.cos(pos.z * 1.4f - simTime * 0.8f),
                    math.sin(pos.z * 2.0f - simTime * 1.1f + pos.x * 0.9f) * 0.6f,
                    math.cos(pos.x * 1.8f + simTime * 1.2f + (float)seed * 0.17f) * math.cos(pos.y * 1.5f - simTime * 0.65f));
                float heightFactor = math.saturate((pos.y - boxMin.y) * 0.6f + 0.25f);
                velocity += turb * (turbulence * smokePresence * heightFactor * dt);
            }

            for (int i = 0; i < emitterCount; i++)
            {
                if (!EmitterActive(i)) continue;
                float weight = EmitterWeight(i, pos);
                if (weight <= 0f) continue;
                FluidEmitterDTO em = emitters[i];
                float3 targetVelocity = em.velocityRate.xyz;
                float blend = math.saturate(weight * dt * 10f);
                velocity = velocity + (targetVelocity - velocity) * blend;
                float3 delta = pos - em.positionRadius.xyz;
                float distance = math.length(delta);
                float3 direction = distance > 0.0001f ? delta / distance : new float3(0f, 1f, 0f);
                velocity += direction * (em.tempFuelRadial.z * weight * dt * 6f);
            }

            if (vorticity > 0f && (scalar.x > 0.015f || scalar.y > 0.02f))
            {
                AddVorticity(pos, h, ref velocity);
            }

            velocity *= math.exp(-damping * dt);

            if (groundCollision != 0 && pos.y < floorY + h * 0.6f && velocity.y < 0f)
                velocity.y = 0f;
            if (collidersEnabled != 0 && ColliderBlocked(pos, h * 0.45f))
                velocity = new float3(0f, 0f, 0f);

            if (!(math.abs(velocity.x) < 1e30f) || !(math.abs(velocity.y) < 1e30f) || !(math.abs(velocity.z) < 1e30f))
                velocity = new float3(0f, 0f, 0f);

            velocityWrite[cell] = new float4(velocity, 0f);
        }
    }
}
