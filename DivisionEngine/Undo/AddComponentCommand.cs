//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using System;

namespace DivisionEngine.Editor.Undo
{
    public class AddComponentCommand : IUndoCommand
    {
        private readonly uint entityId;
        private readonly Type componentType;
        private readonly IComponent component;
        private readonly World? targetWorld;

        public AddComponentCommand(uint entityId, IComponent component, World? world = null)
        {
            this.entityId = entityId;
            componentType = component.GetType();
            this.component = component.Clone();
            targetWorld = world ?? WorldManager.CurrentWorld;
        }

        public string Description => $"Add component {componentType}_{entityId}";

        public World? TargetWorld => targetWorld;

        public void Do()
        {
            var w = targetWorld;
            if (w != null && w.EntityExists(entityId) && !w.HasComponent(entityId, componentType))
                w.AddComponent(entityId, component.Clone());
        }

        public void Undo()
        {
            var w = targetWorld;
            if (w != null && w.EntityExists(entityId))
                w.RemoveComponent(entityId, componentType);
        }
    }
}
