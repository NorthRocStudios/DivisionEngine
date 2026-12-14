//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
namespace DivisionEngine
{
    /// <summary>
    /// Where a system lives. World systems are instantiated once per <see cref="World"/>
    /// and only ever operate on that world. App systems exist once for the whole
    /// application and operate on the active world or on global editor state.
    /// </summary>
    public enum SystemScope
    {
        World,
        App,
    }

    /// <summary>
    /// The base class all systems inherit from.
    /// </summary>
    public abstract class SystemBase
    {
        /// <summary>
        /// Where this system lives. Cross-world editors and engine services override this
        /// with <see cref="SystemScope.App"/> so they are not duplicated per world.
        /// </summary>
        public virtual SystemScope Scope => SystemScope.World;

        /// <summary>
        /// The world this instance belongs to. Null for app systems, or while an app
        /// system is being serviced without an active world.
        /// </summary>
        public World? World { get; internal set; }

        /// <summary>
        /// Priority of this system (lower number = executed first).
        /// Default is 0.
        /// </summary>
        public virtual int Priority => 0;

        /// <summary>
        /// Live call counts, timings and the last exception for this system. Populated by
        /// the world while callbacks run; the editor's Systems window displays it.
        /// </summary>
        public SystemRuntimeStats RuntimeStats { get; } = new();

        /// <summary>
        /// Called once when the editor or player application is launched.
        /// </summary>
        public virtual void AppStart() { }

        /// <summary>
        /// Called once when the world is run.
        /// </summary>
        public virtual void Awake() { }

        /// <summary>
        /// Called once every frame.
        /// </summary>
        public virtual void Update() { }

        /// <summary>
        /// Called once every frame even if not in play mode (only in the editor).
        /// </summary>
        public virtual void EditorUpdate() { }

        /// <summary>
        /// Called once every frame after Update loop has completed.
        /// </summary>
        public virtual void FixedUpdate() { }

        /// <summary>
        /// Called once when the world is stopped or unloaded.
        /// </summary>
        public virtual void Unload() { }

        /// <summary>
        /// Called once when the editor or player application is about to exit.
        /// </summary>
        public virtual void AppExit() { }
        
        /// <summary>
        /// Called before every render thread execution step.
        /// </summary>
        public virtual void Render() { }
    }
}
