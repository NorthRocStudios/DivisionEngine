//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using Material.Icons;
using ReactiveUI;

namespace DivisionEngine.Editor.ViewModels
{
    /// <summary>What a Properties window is pinned to while its lock is active.</summary>
    public enum PropertiesLockKind
    {
        /// <summary>Not locked to anything.</summary>
        None,
        /// <summary>Pinned to an entity in the current world.</summary>
        Entity,
        /// <summary>Pinned to an asset in the project.</summary>
        Asset,
    }

    /// <summary>
    /// View model for a Properties window. Beyond the shared title/icon it carries the
    /// inspector lock: a locked window keeps showing one entity or asset while the
    /// editor selection moves on, which is what allows several inspectors to edit
    /// different objects at once.
    /// </summary>
    public partial class PropertiesWindowViewModel : EditorWindowViewModel
    {
        private const int MaxTargetNameLength = 32;

        private bool isLocked;
        private PropertiesLockKind lockKind;
        private uint lockedEntityId;
        private World? lockedEntityWorld;
        private bool lockWorldPinned;
        private string? lockedAssetId;
        private string? lockedTargetName;

        public PropertiesWindowViewModel()
        {
            Title = "Properties";
            Icon = MaterialIconKind.Build;
        }

        /// <summary>True when this window is pinned to <see cref="LockKind"/>'s target.</summary>
        public bool IsLocked
        {
            get => isLocked;
            private set => this.RaiseAndSetIfChanged(ref isLocked, value);
        }

        /// <summary>The kind of object this window is locked to.</summary>
        public PropertiesLockKind LockKind
        {
            get => lockKind;
            private set => this.RaiseAndSetIfChanged(ref lockKind, value);
        }

        /// <summary>Entity ID of the locked target when <see cref="LockKind"/> is Entity.</summary>
        public uint LockedEntityId
        {
            get => lockedEntityId;
            private set => this.RaiseAndSetIfChanged(ref lockedEntityId, value);
        }

        /// <summary>
        /// World that owns <see cref="LockedEntityId"/>. Entity IDs are world-local, so the
        /// lock must carry the world or it would resolve to another world's same-ID entity
        /// once the active world changes.
        /// </summary>
        public World? LockedEntityWorld
        {
            get => lockedEntityWorld;
            private set => this.RaiseAndSetIfChanged(ref lockedEntityWorld, value);
        }

        /// <summary>
        /// True when the lock names its owning world. Layouts written before locks carried
        /// their world leave this false so the view may fall back to the active world; a
        /// stored world that no longer resolves stays pinned so it cannot silently retarget
        /// to another world's entity with the same ID.
        /// </summary>
        public bool LockWorldPinned => lockWorldPinned;

        /// <summary>Asset GUID of the locked target when <see cref="LockKind"/> is Asset.</summary>
        public string? LockedAssetId
        {
            get => lockedAssetId;
            private set => this.RaiseAndSetIfChanged(ref lockedAssetId, value);
        }

        /// <summary>The display name captured for the locked target, when one is known.</summary>
        public string? LockTargetName => lockedTargetName;

        /// <summary>
        /// Pins this window to an entity. The name is only used for the tab title; the
        /// view resolves the live name when it displays the target.
        /// </summary>
        public bool LockEntity(uint entityId, string? displayName, World? world = null)
        {
            if (entityId == uint.MaxValue) return false;

            LockKind = PropertiesLockKind.Entity;
            LockedEntityId = entityId;
            LockedEntityWorld = world ?? WorldManager.CurrentWorld;
            lockWorldPinned = LockedEntityWorld != null;
            LockedAssetId = null;
            lockedTargetName = displayName;
            IsLocked = true;
            UpdateLockTitle();
            return true;
        }

        /// <summary>Pins this window to an asset.</summary>
        public bool LockAsset(string assetId, string? displayName)
        {
            if (string.IsNullOrWhiteSpace(assetId)) return false;

            LockKind = PropertiesLockKind.Asset;
            LockedEntityId = uint.MaxValue;
            LockedEntityWorld = null;
            lockWorldPinned = false;
            LockedAssetId = assetId;
            lockedTargetName = displayName;
            IsLocked = true;
            UpdateLockTitle();
            return true;
        }

        /// <summary>Stops following one target and returns the window to the live selection.</summary>
        public void Unlock()
        {
            IsLocked = false;
            LockKind = PropertiesLockKind.None;
            LockedEntityId = uint.MaxValue;
            LockedEntityWorld = null;
            lockWorldPinned = false;
            LockedAssetId = null;
            lockedTargetName = null;
            UpdateLockTitle();
        }

        /// <summary>
        /// Fills in the world for an entity lock restored from a layout that predates
        /// world-aware locks, so later active-world switches cannot retarget the lock.
        /// </summary>
        /// <param name="world">World that turned out to own the locked entity.</param>
        public void SetLockedEntityWorld(World? world)
        {
            if (LockKind != PropertiesLockKind.Entity) return;
            LockedEntityWorld = world;
            lockWorldPinned = world != null;
        }

        /// <summary>
        /// Restores a lock read from an editor layout. The target name is resolved by the
        /// view once the world or asset database is available.
        /// </summary>
        /// <param name="kind">Lock kind stored in the layout.</param>
        /// <param name="entityId">Locked entity ID for an entity lock.</param>
        /// <param name="assetId">Locked asset GUID for an asset lock.</param>
        /// <param name="world">World that owns the locked entity, if it could be resolved.</param>
        /// <param name="worldSpecified">
        /// True when the layout stored which world the lock belongs to. For such a lock a
        /// null <paramref name="world"/> means the world is not loaded, not that the active
        /// world should be adopted.
        /// </param>
        public void RestoreLock(PropertiesLockKind kind, uint entityId, string? assetId,
            World? world = null, bool worldSpecified = false)
        {
            switch (kind)
            {
                case PropertiesLockKind.Entity when entityId != uint.MaxValue:
                    LockKind = PropertiesLockKind.Entity;
                    LockedEntityId = entityId;
                    LockedEntityWorld = world;
                    lockWorldPinned = worldSpecified;
                    LockedAssetId = null;
                    lockedTargetName = null;
                    IsLocked = true;
                    UpdateLockTitle();
                    break;

                case PropertiesLockKind.Asset when !string.IsNullOrWhiteSpace(assetId):
                    LockKind = PropertiesLockKind.Asset;
                    LockedEntityId = uint.MaxValue;
                    LockedEntityWorld = null;
                    lockWorldPinned = false;
                    LockedAssetId = assetId;
                    lockedTargetName = null;
                    IsLocked = true;
                    UpdateLockTitle();
                    break;

                default:
                    Unlock();
                    break;
            }
        }

        /// <summary>
        /// Updates the name shown in the tab title after the view resolves the locked
        /// target (or discovers that it no longer exists).
        /// </summary>
        public void SetLockTargetName(string? displayName)
        {
            if (!IsLocked) return;
            lockedTargetName = displayName;
            UpdateLockTitle();
        }

        private void UpdateLockTitle()
        {
            if (!IsLocked)
            {
                Title = "Properties";
                return;
            }

            if (string.IsNullOrWhiteSpace(lockedTargetName))
            {
                Title = "Properties (Locked)";
                return;
            }

            // The tab icon already identifies this as a Properties window, so the title
            // can use the whole label for the object and save scarce tab-strip room.
            string name = lockedTargetName.Trim();
            if (name.Length > MaxTargetNameLength)
                name = name[..(MaxTargetNameLength - 3)] + "...";

            Title = name;
        }
    }
}
