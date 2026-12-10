//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using DivisionEngine.Editor.ViewModels;
using DivisionEngine.Editor.Windowing;
using System;
using System.IO;

namespace DivisionEngine.Editor;

/// <summary>
/// Opens a <c>.dsdf</c> model in a new Geometry Editor tab.
/// </summary>
/// <remarks>
/// Used by the Assets window (double-click / context menu) and by the Demo Library.
/// The editor is created normally, which means it owns its graph, undo history and
/// preview; importing the document is the same code path as the toolbar's Import action.
/// The tab is titled with the model name so several open models stay distinguishable.
/// </remarks>
public static class GeometryEditorLauncher
{
    /// <summary>
    /// Opens <paramref name="path"/> in the main window's centre tab group.
    /// </summary>
    /// <param name="path">Path to a <c>.dsdf</c> file.</param>
    /// <returns>The opened editor, or null when the document or host window is unavailable.</returns>
    public static GeometryEditorViewModel? OpenDocument(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            Debug.Warning($"Geometry Editor: cannot open missing DSDF file '{path}'");
            return null;
        }

        if (App.MainWindow?.DataContext is not MainWindowViewModel host)
        {
            Debug.Warning("Geometry Editor: no main editor window is available.");
            return null;
        }

        GeometryEditorViewModel editor = new();
        if (!editor.ImportDocument(path)) return null;

        DockGroupNode? group = host.Layout.FindGroupByZone("center");
        if (group is null)
        {
            Debug.Warning("Geometry Editor: the layout has no tab group to open the model in.");
            return null;
        }

        host.Layout.AddTab(group, editor);
        group.SelectedTab = editor;
        App.MainWindow?.Activate();
        Debug.Info($"Opened DSDF model '{Path.GetFileName(path)}' in the Geometry Editor");
        return editor;
    }
}
