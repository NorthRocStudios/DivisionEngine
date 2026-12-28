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
    /// Scalar step: advects (smoke density, normalised temperature, fuel, flame) through
    /// the projected velocity field, injects preset/entity sources, burns fuel above the
    /// ignition temperature, produces smoke/flame, and cools/dissipates the gas.
    /// </summary>
    [Shader]
    public struct FluidSimScalarShader
    {
        public int resolution;
        public float dt;
        public float simTime;
        public int emitterCount;
        public int colliderCount;
        public int groundCollision;
        public int collidersEnabled;
        public float3 boxMin;
        public float3 boxSize;
        public float ignitionTemperature; // normalised 0..1
        public float burnRate;
        public float heatRelease;
        public float smokeYield;
        public float smokeDissipation;
        public float temperatureCooling;

        [ShaderResource] public Texture3D<float4> velocityRead;
        [ShaderResource] public Texture3D<float4> scalarRead;
        [ShaderResource] public StructuredBuffer<FluidEmitterDTO> emitters;
        [ShaderResource] public StructuredBuffer<FluidColliderDTO> colliders;
        [ShaderResource] public StructuredBuffer<float4> floorField;
        [ShaderResource] public RWTexture3D<float4> scalarWrite;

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
            return new float3(
                math.clamp((pos.x - boxMin.x) / boxSize.x, 0.5f * invN, 1f - 0.5f * invN),
                math.clamp((pos.y - boxMin.y) / boxSize.y, 0.5f * invN, 1f - 0.5f * invN),
                math.clamp((pos.z - boxMin.z) / boxSize.z, 0.5f * invN, 1f - 0.5f * invN));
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
                float heX = math.max(c.halfExtentsShape.x, 0.0001f);
                float heY = math.max(c.halfExtentsShape.y, 0.0001f);
                float heZ = math.max(c.halfExtentsShape.z, 0.0001f);
                float qx = math.abs(local.x) - heX;
                float qy = math.abs(local.y) - heY;
                float qz = math.abs(local.z) - heZ;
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

            float4 state = new float4(0f, 0f, 0f, 0f);
            float3 velocity = SampleVelocity(pos);
            float3 back = pos - velocity * dt;
            if (InsideVolume(back))
            {
                float backFloor = FloorAt(back);
                bool absorbed = false;
                if (groundCollision != 0 && back.y < backFloor) absorbed = true;
                if (collidersEnabled != 0 && ColliderBlocked(back, h * 0.3f)) absorbed = true;
                if (!absorbed) state = SampleScalar(back);
            }

            bool solid = (groundCollision != 0 && pos.y < floorY)
                || (collidersEnabled != 0 && ColliderBlocked(pos, h * 0.3f));
            if (solid)
            {
                scalarWrite[cell] = new float4(0f, 0f, 0f, 0f);
                return;
            }

            float4 source = new float4(0f, 0f, 0f, 0f);
            for (int i = 0; i < emitterCount; i++)
            {
                if (!EmitterActive(i)) continue;
                float weight = EmitterWeight(i, pos);
                if (weight <= 0f) continue;
                FluidEmitterDTO em = emitters[i];
                float temperature = math.clamp((em.tempFuelRadial.x - 300f) / 1700f, 0f, 1f);
                float fuel = math.saturate(em.tempFuelRadial.y);
                float sootYield = math.max(em.timing.w, 0f);
                float smoke = em.velocityRate.w * sootYield * weight * dt;
                state.x += smoke;
                state.y = math.max(state.y, temperature * weight);
                state.z = math.max(state.z, fuel * weight);
                state.w = math.max(state.w, math.saturate(em.tempFuelRadial.w) * weight * 0.5f);
                source.x = math.max(source.x, smoke);
                source.y = math.max(source.y, temperature * weight);
                source.z = math.max(source.z, fuel * weight);
            }

            float smokeDensity = math.max(state.x, 0f);
            float temperatureNorm = math.saturate(state.y);
            float fuelAmount = math.saturate(state.z);
            float flame = math.saturate(state.w);

            float ign = math.max(ignitionTemperature, 0.02f);
            if (temperatureNorm > ign && fuelAmount > 0.001f)
            {
                float reaction = math.saturate((temperatureNorm - ign) / math.max(1f - ign, 0.05f));
                float burn = math.min(fuelAmount, fuelAmount * burnRate * (0.25f + 0.75f * reaction) * dt);
                fuelAmount -= burn;
                temperatureNorm = math.saturate(temperatureNorm + burn * heatRelease * 1.6f);
                smokeDensity += burn * smokeYield * 1.2f;
                float targetFlame = math.saturate(burn / math.max(dt, 0.0001f) * 8f + reaction * 0.7f);
                flame = math.max(flame * 0.85f, targetFlame);
            }
            else
            {
                flame *= math.exp(-6f * dt);
            }

            flame = math.saturate(flame * math.exp(-1.2f * dt));
            temperatureNorm *= math.exp(-temperatureCooling * dt);
            smokeDensity *= math.exp(-smokeDissipation * dt);

            scalarWrite[cell] = new float4(math.clamp(smokeDensity, 0f, 12f),
                math.saturate(temperatureNorm), math.saturate(fuelAmount), flame);
        }
    }
}
