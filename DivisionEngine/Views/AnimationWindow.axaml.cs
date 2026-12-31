//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using DivisionEngine.Animations;
using DivisionEngine.Editor.Settings;
using DivisionEngine.Editor.Undo;
using DivisionEngine.Editor.ViewModels;
using DivisionEngine.MathUtilities;
using Material.Icons;
using Material.Icons.Avalonia;
using System;
using System.Collections.Generic;
using System.Linq;
using Math = System.Math;

namespace DivisionEngine.Editor
{
    /// <summary>
    /// The Animation window: a clip-based timeline (tracks, clips, ruler, playhead, in/out
    /// range) over a dope-sheet/curve key editor.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The window is the editor shell around <see cref="TimelineView"/> and
    /// <see cref="DopeSheetView"/>: it owns the active sequence, the undo session, the viewport
    /// preview and the shared Play/Stop state. Play is deliberately the same engine play mode
    /// the main toolbar uses - pressing it here enters play mode, the main toolbar lights up,
    /// and <see cref="AnimationPlaybackSystem"/> plays the active sequence while the engine
    /// runs. Scrubbing outside play mode previews the pose non-destructively.
    /// </para>
    /// <para>
    /// Chrome is built in code (like the Environment and Node Editor windows) so the window can
    /// be composed from the shared editor styles without a second XAML hierarchy for every
    /// toolbar state.
    /// </para>
    /// </remarks>
    public partial class AnimationWindow : EditorWindow
    {
        private enum KeyPane
        {
            DopeSheet,
            Curves,
        }

        private sealed record CurveChannelItem(AnimationProperty Property, AnimationChannel Channel)
        {
            public string DisplayName =>
                $"{AnimationFieldCatalog.GetComponentDisplayName(
                    AnimationFieldCatalog.ResolveComponentType(Property.ComponentType) ?? typeof(object))} · {Channel.DisplayName}";
        }

        private const string DefaultStatus =
            "Wheel: scroll  ·  Ctrl+Wheel: zoom  ·  Space: play/stop  ·  B: split clip  ·  Del: delete";

        private readonly AnimationScenePreview preview = new();
        private readonly List<CurveChannelItem> curveChannels = [];

        private TimelineView timeline = null!;
        private DopeSheetView dopeSheet = null!;
        private CurveCanvas curveCanvas = null!;
        private Border curveHost = null!;
        private TextBlock curveEmptyText = null!;
        private ComboBox sequenceCombo = null!;
        private ComboBox channelCombo = null!;
        private ToggleButton dopeTab = null!;
        private ToggleButton curvesTab = null!;
        private ToggleButton recordToggle = null!;
        private ToggleButton snapToggle = null!;
        private ToggleButton loopToggle = null!;
        private Button playButton = null!;
        private Button sequenceActionsButton = null!;
        private MaterialIcon playIcon = null!;
        private Button pauseButton = null!;
        private MaterialIcon pauseIcon = null!;
        private TextBlock timecodeText = null!;
        private TextBlock fpsText = null!;
        private TextBlock statusText = null!;
        private TextBlock clipLabel = null!;

        private AnimationSequence? sequence;
        private World? world;
        private AnimationEditSession? editSession;
        private KeyPane keyPane = KeyPane.DopeSheet;
        private AnimationProperty? curveProperty;
        private AnimationChannel? curveChannel;
        private string? curveClipId;
        private bool attached;
        private bool suppressSequenceSelection;
        private bool suppressChannelSelection;
        private bool pendingCurveEdit;
        private bool framedOnce;
        private bool updatingTransport;
        private DispatcherTimer? uiTimer;
        private DispatcherTimer? curveCommitTimer;
        private DispatcherTimer? statusTimer;
        private ContextMenu? sequenceActionsMenu;

        /// <summary>Creates the animation window.</summary>
        public AnimationWindow()
        {
            InitializeComponent();
            BuildUi();
        }

        /// <summary>Current active sequence, exposed for tests.</summary>
        internal AnimationSequence? Sequence => sequence;

        /// <summary>The timeline control, exposed for tests.</summary>
        internal TimelineView Timeline => timeline;

        /// <summary>The dope sheet control, exposed for tests.</summary>
        internal DopeSheetView DopeSheet => dopeSheet;

        /// <summary>True while the Curves pane is the visible key editor. For tests.</summary>
        internal bool CurvesPaneVisible => curveHost?.IsVisible == true;

        /// <summary>The curve editor hosted by the Curves pane, exposed for tests.</summary>
        internal CurveCanvas CurveEditor => curveCanvas;

        /// <summary>Moves the playhead exactly as a ruler click would. For tests.</summary>
        /// <param name="time">Sequence time in seconds.</param>
        internal void SetPlayheadForTest(float time)
        {
            timeline.SetPlayhead(time, snap: false);
            OnPlayheadMoved();
        }

        /// <summary>Selects a clip and refreshes the key editor. For tests.</summary>
        /// <param name="clip">Clip to select.</param>
        internal void SelectClipForTest(AnimationClip clip)
        {
            timeline.SelectClip(clip);
            OnTimelineSelectionChanged();
        }

        /// <summary>Switches to the Curves pane and frames a channel. For tests.</summary>
        /// <param name="property">Property that owns the channel.</param>
        /// <param name="channel">Channel to edit.</param>
        internal void ShowCurvesForTest(AnimationProperty property, AnimationChannel channel)
        {
            SetKeyPane(KeyPane.Curves);
            OnCurveRequested(property, channel);
        }

        /// <summary>Switches back to the Dope Sheet pane. For tests.</summary>
        internal void ShowDopeSheetForTest() => SetKeyPane(KeyPane.DopeSheet);

        /// <summary>Presses the shared Play/Stop button. For tests.</summary>
        internal void TogglePlayModeForTest() => TogglePlayMode();

        /// <summary>Presses the Pause/Resume button. For tests.</summary>
        internal void TogglePauseForTest() => TogglePause();

        /// <summary>Opens the sequence actions menu and returns that menu. For tests.</summary>
        internal ContextMenu? OpenSequenceActionsForTest()
        {
            ShowSequenceActions();
            return sequenceActionsMenu;
        }

        /// <summary>Toolbar button that anchors the sequence actions menu. For tests.</summary>
        internal Button SequenceActionsButton => sequenceActionsButton;

        // ================================== build =================================

        private void BuildUi()
        {
            DockPanel root = new() { LastChildFill = true };

            Border statusBar = new()
            {
                Classes = { "anim-status" },
                Child = statusText = new TextBlock
                {
                    Classes = { "anim-status-text" },
                    Text = DefaultStatus,
                },
            };
            DockPanel.SetDock(statusBar, Dock.Bottom);
            root.Children.Add(statusBar);

            ScrollViewer toolbarScroll = new()
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Height = 30,
                Content = BuildToolbar()
            };
            DockPanel.SetDock(toolbarScroll, Dock.Top);
            root.Children.Add(toolbarScroll);

            Grid main = new()
            {
                RowDefinitions =
                {
                    new RowDefinition(new GridLength(3, GridUnitType.Star)) { MinHeight = 120 },
                    new RowDefinition(GridLength.Auto),
                    new RowDefinition(new GridLength(2, GridUnitType.Star)) { MinHeight = 110 },
                },
            };

            timeline = new TimelineView { MinHeight = 80 };
            timeline.State.ViewChanged += timeline.InvalidateVisual;
            timeline.ContentChanged += OnModelEdited;
            timeline.PlayheadChanged += OnPlayheadMoved;
            timeline.SelectionChanged += OnTimelineSelectionChanged;
            timeline.ClipActivated += OnClipActivated;
            timeline.StatusMessage += message => SetStatus(message);
            timeline.ToggleSnapRequested += ToggleSnap;
            timeline.TogglePlaybackRequested += TogglePlayMode;
            timeline.SizeChanged += (_, _) =>
            {
                if (framedOnce || timeline.Bounds.Width < 400) return;
                framedOnce = true;
                timeline.FrameAll();
            };
            Grid.SetRow(timeline, 0);
            main.Children.Add(timeline);

            GridSplitter splitter = new()
            {
                ResizeDirection = GridResizeDirection.Rows,
                ResizeBehavior = GridResizeBehavior.PreviousAndNext,
                Classes = { "anim-splitter-row" },
            };
            Grid.SetRow(splitter, 1);
            main.Children.Add(splitter);

            Grid keyPane = new()
            {
                RowDefinitions =
                {
                    new RowDefinition(GridLength.Auto),
                    new RowDefinition(new GridLength(1, GridUnitType.Star)),
                },
            };
            keyPane.Children.Add(BuildKeyPaneHeader());

            Grid keyContent = new()
            {
                RowDefinitions = { new RowDefinition(new GridLength(1, GridUnitType.Star)) },
            };
            dopeSheet = new DopeSheetView { State = timeline.State, IsVisible = true };
            dopeSheet.ContentChanged += OnModelEdited;
            dopeSheet.SelectionChanged += OnDopeSelectionChanged;
            dopeSheet.StatusMessage += message => SetStatus(message);
            dopeSheet.CurveRequested += OnCurveRequested;
            keyContent.Children.Add(dopeSheet);

            curveCanvas = new CurveCanvas
            {
                Height = double.NaN,
                MinHeight = 90,
                VerticalAlignment = VerticalAlignment.Stretch,
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            curveCanvas.CurveChanged += OnCurveEdited;
            curveEmptyText = new TextBlock
            {
                Text = "Select an animated channel to edit its curve.",
                Classes = { "anim-curve-empty" },
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
            };
            curveHost = new Border
            {
                Classes = { "anim-curve-host" },
                IsVisible = false,
                Child = new Grid
                {
                    RowDefinitions = { new RowDefinition(new GridLength(1, GridUnitType.Star)) },
                    Children = { curveCanvas, curveEmptyText },
                },
            };
            keyContent.Children.Add(curveHost);
            Grid.SetRow(keyContent, 1);
            keyPane.Children.Add(keyContent);

            Grid.SetRow(keyPane, 2);
            main.Children.Add(keyPane);

            root.Children.Add(main);
            MainBorder.Child = root;

            uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
            uiTimer.Tick += (_, _) => OnUiTick();

            curveCommitTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
            curveCommitTimer.Tick += (_, _) => FlushCurveEdit();

            statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4.5) };
            statusTimer.Tick += (_, _) =>
            {
                statusTimer?.Stop();
                SetStatus(DefaultStatus, transient: false);
            };

            AddHandler(KeyDownEvent, OnRootKeyDown, RoutingStrategies.Tunnel);
            SetStatus(DefaultStatus, transient: false);
        }

        private DockPanel BuildToolbar()
        {
            DockPanel toolbar = new() { Classes = { "anim-toolbar" } };

            StackPanel right = new()
            {
                Orientation = Orientation.Horizontal,
                Spacing = 10,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 10, 0),
            };
            timecodeText = new TextBlock
            {
                Text = "00:00:00:00 / 00:00:00:00",
                Classes = { "anim-timecode" },
                VerticalAlignment = VerticalAlignment.Center,
            };
            fpsText = new TextBlock
            {
                Classes = { "anim-fps" },
                VerticalAlignment = VerticalAlignment.Center,
            };
            right.Children.Add(timecodeText);
            right.Children.Add(fpsText);
            DockPanel.SetDock(right, Dock.Right);
            toolbar.Children.Add(right);

            StackPanel left = new()
            {
                Orientation = Orientation.Horizontal,
                Spacing = 2,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0, 6, 0),
            };

            sequenceCombo = new ComboBox
            {
                Width = 170,
                Classes = { "anim-sequence-combo" },
                VerticalAlignment = VerticalAlignment.Center,
                ItemTemplate = new FuncDataTemplate<AnimationSequence>((target, _) =>
                        new TextBlock
                        {
                            Text = target?.Name ?? string.Empty,
                            FontSize = 11,
                            VerticalAlignment = VerticalAlignment.Center,
                        })
            };
            sequenceCombo.SelectionChanged += (_, _) =>
            {
                if (suppressSequenceSelection) return;
                if (sequenceCombo.SelectedItem is AnimationSequence selected && !ReferenceEquals(selected, sequence))
                {
                    if (EngineCore.IsInPlayMode)
                    {
                        SetStatus("Stop playback before switching sequences.");
                        RefreshSequenceCombo();
                        return;
                    }
                    AnimationWorkspace.SetActive(selected);
                    BindSequence(selected);
                }
            };
            left.Children.Add(sequenceCombo);

            left.Children.Add(CreateToolButton(MaterialIconKind.Plus, "New sequence", () =>
            {
                if (EngineCore.IsInPlayMode)
                {
                    SetStatus("Stop playback before creating a sequence.");
                    return;
                }
                AnimationSequence created = AnimationWorkspace.CreateSequence(null);
                RefreshSequenceCombo();
                BindSequence(created);
                SetStatus($"Created sequence \"{created.Name}\".");
            }));
            left.Children.Add(CreateToolButton(MaterialIconKind.Cog, "Sequence settings", OpenSequenceSettings));
            sequenceActionsButton = CreateToolButton(MaterialIconKind.DotsGrid, "Sequence actions", ShowSequenceActions);
            left.Children.Add(sequenceActionsButton);
            left.Children.Add(EditorUI.CreateToolbarDivider());

            left.Children.Add(CreateToolButton(MaterialIconKind.SkipPrevious, "Go to start", () => SeekToRangeEdge(true)));
            left.Children.Add(CreateToolButton(MaterialIconKind.ChevronLeft, "Previous frame", () => StepFrames(-1)));

            playButton = new Button
            {
                Classes = { "anim-transport-button", "anim-play-button" },
            };
            playIcon = new MaterialIcon
            {
                Kind = MaterialIconKind.Play,
                Width = 18,
                Height = 18,
            };
            playButton.Content = playIcon;
            playButton.Click += (_, _) => TogglePlayMode();
            ToolTip.SetTip(playButton, "Play / Stop (same engine play state as the main toolbar)");
            left.Children.Add(playButton);

            pauseButton = new Button { Classes = { "anim-transport-button" } };
            pauseIcon = new MaterialIcon { Kind = MaterialIconKind.Pause, Width = 16, Height = 16 };
            pauseButton.Content = pauseIcon;
            pauseButton.Click += (_, _) => TogglePause();
            ToolTip.SetTip(pauseButton, "Pause / Resume");
            left.Children.Add(pauseButton);

            left.Children.Add(CreateToolButton(MaterialIconKind.ChevronRight, "Next frame", () => StepFrames(1)));
            left.Children.Add(CreateToolButton(MaterialIconKind.SkipNext, "Go to end", () => SeekToRangeEdge(false)));
            left.Children.Add(EditorUI.CreateToolbarDivider());

            recordToggle = CreateToggleButton(MaterialIconKind.Circle, "Auto-key: write keys when a bound property changes",
                on => AnimationRecordService.SetRecording(on));
            recordToggle.Classes.Add("anim-record-toggle");
            left.Children.Add(recordToggle);
            left.Children.Add(CreateToolButton(MaterialIconKind.KeyPlus, "Key the selected property at the playhead",
                () => dopeSheet.KeySelected()));
            left.Children.Add(EditorUI.CreateToolbarDivider());

            snapToggle = CreateToggleButton(MaterialIconKind.ViewGrid, "Snap to frames, clip edges, keys and the playhead",
                on =>
                {
                    timeline.SnapEnabled = on;
                    SetStatus(on ? "Snapping on." : "Snapping off.");
                }, initial: true);
            left.Children.Add(snapToggle);

            loopToggle = CreateToggleButton(MaterialIconKind.AllInclusive, "Loop playback inside the in/out range",
                on =>
                {
                    if (sequence == null || sequence.Loop == on) return;
                    timeline.EditOnce(on ? "Enable loop" : "Disable loop", () => sequence.Loop = on);
                    RefreshSequenceUi();
                }, initial: true);
            left.Children.Add(loopToggle);
            left.Children.Add(EditorUI.CreateToolbarDivider());
            left.Children.Add(CreateToolButton(MaterialIconKind.PlusBox, "Add an animation track for the selected entity",
                () => timeline.AddTrackFromSelectedEntity()));
            left.Children.Add(CreateToolButton(MaterialIconKind.FitToPage, "Frame the whole sequence",
                () => timeline.FrameAll()));

            toolbar.Children.Add(left);
            return toolbar;
        }

        private DockPanel BuildKeyPaneHeader()
        {
            DockPanel header = new() { Classes = { "anim-pane-header" } };

            StackPanel right = new()
            {
                Orientation = Orientation.Horizontal,
                Spacing = 2,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0),
            };
            right.Children.Add(CreateToolButton(MaterialIconKind.Keyboard, "Key current value at the playhead",
                () => dopeSheet.KeySelected()));
            right.Children.Add(CreateToolButton(MaterialIconKind.Plus, "Add key at the playhead",
                () => dopeSheet.AddKeyAtPlayhead()));
            right.Children.Add(CreateToolButton(MaterialIconKind.Delete, "Delete selected keys",
                () => dopeSheet.DeleteSelectedKeys()));
            right.Children.Add(EditorUI.CreateToolbarDivider());
            right.Children.Add(CreateToolButton(MaterialIconKind.ChartLine, "Edit the selected channel in the curve editor",
                () => OpenCurvesForSelection()));
            right.Children.Add(CreateToolButton(MaterialIconKind.FitToPage, "Frame the whole curve", () =>
            {
                if (keyPane == KeyPane.Curves) curveCanvas.FrameAll();
                else timeline.FrameAll();
            }));
            DockPanel.SetDock(right, Dock.Right);
            header.Children.Add(right);

            StackPanel left = new()
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0, 6, 0),
            };
            dopeTab = new ToggleButton
            {
                Classes = { "anim-tab" },
                IsChecked = true,
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 5,
                    Children =
                    {
                        new MaterialIcon { Kind = MaterialIconKind.KeyPlus, Width = 14, Height = 14 },
                        new TextBlock { Text = "Dope Sheet", FontSize = 11 },
                    },
                }
            };
            dopeTab.Click += (_, _) => SetKeyPane(KeyPane.DopeSheet);
            left.Children.Add(dopeTab);

            curvesTab = new ToggleButton
            {
                Classes = { "anim-tab" },
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 5,
                    Children =
                    {
                        new MaterialIcon { Kind = MaterialIconKind.ChartLine, Width = 14, Height = 14 },
                        new TextBlock { Text = "Curves", FontSize = 11 },
                    },
                }
            };
            curvesTab.Click += (_, _) => SetKeyPane(KeyPane.Curves);
            left.Children.Add(curvesTab);

            channelCombo = new ComboBox
            {
                Width = 240,
                Classes = { "anim-channel-combo" },
                IsVisible = false,
                VerticalAlignment = VerticalAlignment.Center,
                ItemTemplate = new FuncDataTemplate<CurveChannelItem>((item, _) =>
                        new TextBlock { Text = item?.DisplayName ?? string.Empty, FontSize = 10 })
            };
            channelCombo.SelectionChanged += (_, _) =>
            {
                if (suppressChannelSelection) return;
                if (channelCombo.SelectedItem is CurveChannelItem item) LoadCurve(item);
            };
            left.Children.Add(channelCombo);

            clipLabel = new TextBlock
            {
                Classes = { "anim-clip-label" },
                VerticalAlignment = VerticalAlignment.Center,
            };
            left.Children.Add(clipLabel);

            header.Children.Add(left);
            return header;
        }

        private static Button CreateToolButton(MaterialIconKind icon, string tooltip, Action click)
        {
            MaterialIcon glyph = new() { Kind = icon, Width = 16, Height = 16 };
            Button button = new()
            {
                Classes = { "editor-tool-button", "icon" },
                Content = glyph,
            };
            button.Click += (_, _) => click();
            ToolTip.SetTip(button, tooltip);
            return button;
        }

        private ToggleButton CreateToggleButton(MaterialIconKind icon, string tooltip,
            Action<bool> onChanged, bool initial = false)
        {
            MaterialIcon glyph = new() { Kind = icon, Width = 15, Height = 15 };
            ToggleButton toggle = new()
            {
                Classes = { "anim-toggle" },
                Content = glyph,
                IsChecked = initial,
            };
            toggle.IsCheckedChanged += (_, _) =>
            {
                if (updatingTransport) return;
                onChanged(toggle.IsChecked == true);
            };
            ToolTip.SetTip(toggle, tooltip);
            return toggle;
        }

        // ============================= lifecycle =================================

        /// <inheritdoc />
        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnAttachedToVisualTree(e);
            if (attached) return;
            attached = true;

            EngineCore.PlayModeChanged += OnPlayModeChanged;
            EngineCore.PlayModeEntering += OnPlayModeEntering;
            EngineCore.PauseChanged += OnPauseChanged;
            UndoManager.UndoStateRestored += OnUndoStateRestored;
            AnimationWorkspace.SequencesChanged += OnSequencesChanged;
            AnimationWorkspace.ActiveChanged += OnWorkspaceActiveChanged;
            AnimationRecordService.RecordingChanged += OnRecordingChanged;
            AnimationRecordService.FieldRecorded += OnFieldRecorded;
            WorldManager.WorldsChanged += OnWorldsChanged;

            AnimationSequence active = AnimationWorkspace.EnsureActive();
            RefreshSequenceCombo();
            BindSequence(active);
            UpdateTransportUi();
            uiTimer?.Start();
            SetFocusSafe();
        }

        /// <inheritdoc />
        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnDetachedFromVisualTree(e);
            if (!attached) return;
            attached = false;

            EngineCore.PlayModeChanged -= OnPlayModeChanged;
            EngineCore.PlayModeEntering -= OnPlayModeEntering;
            EngineCore.PauseChanged -= OnPauseChanged;
            UndoManager.UndoStateRestored -= OnUndoStateRestored;
            AnimationWorkspace.SequencesChanged -= OnSequencesChanged;
            AnimationWorkspace.ActiveChanged -= OnWorkspaceActiveChanged;
            AnimationRecordService.RecordingChanged -= OnRecordingChanged;
            AnimationRecordService.FieldRecorded -= OnFieldRecorded;
            WorldManager.WorldsChanged -= OnWorldsChanged;

            uiTimer?.Stop();
            curveCommitTimer?.Stop();
            statusTimer?.Stop();
            FlushCurveEdit();
            preview.Hide();
            // Playback and auto-key are owned by AnimationWorkspace, not by this view: a dock
            // tab is unloaded whenever another tab is selected, and hiding the Animation tab
            // must not stop the sequence or disarm recording. The workspace clears them on
            // project close (or the user turns recording off explicitly).
        }

        private void SetFocusSafe() => Dispatcher.UIThread.Post(() => timeline?.Focus(), DispatcherPriority.Loaded);

        // ============================== binding ==================================

        private void BindSequence(AnimationSequence? target)
        {
            bool hadPreview = preview.HasSnapshot;
            preview.Hide();
            FlushCurveEdit();

            sequence = target;
            world = target == null ? null : AnimationWorkspace.ResolveWorld(target);
            if (target != null) target.SetPlayhead(target.Playhead);
            else if (DataContext is AnimationWindowViewModel emptyViewModel) emptyViewModel.Title = "Animation";

            timeline.SetSequence(target);
            timeline.World = world;
            dopeSheet.SetSequence(target);
            dopeSheet.SetClip(null, null);
            dopeSheet.World = world;
            dopeSheet.RebuildRows();
            editSession = target == null ? null : new AnimationEditSession(target);
            timeline.EditSession = editSession;
            dopeSheet.EditSession = editSession;

            // Playback and recording belong to the workspace; keep them in step with the world
            // this window resolved without clearing them on detach.
            AnimationWorkspace.SyncServices();

            RefreshSequenceCombo();
            RefreshSequenceUi();
            SetKeyPane(KeyPane.DopeSheet);
            ClearCurveChannels();
            framedOnce = false;
            timeline.FrameAll();

            if (hadPreview && target != null && !EngineCore.IsInPlayMode)
                preview.Show(target, world);

            UpdateTimecode();
            UpdateTransportUi();
            SetStatus(target == null ? "No sequence." : $"Editing \"{target.Name}\".", transient: false);
        }

        private void RefreshSequenceCombo()
        {
            suppressSequenceSelection = true;
            try
            {
                List<AnimationSequence> items = [.. AnimationWorkspace.Sequences];
                sequenceCombo.ItemsSource = items;
                sequenceCombo.SelectedItem = sequence == null
                    ? null
                    : items.FirstOrDefault(candidate => ReferenceEquals(candidate, sequence));
            }
            finally
            {
                suppressSequenceSelection = false;
            }
        }

        private void RefreshSequenceUi()
        {
            if (sequence == null) return;

            updatingTransport = true;
            try
            {
                loopToggle.IsChecked = sequence.Loop;
                snapToggle.IsChecked = timeline.SnapEnabled;
                recordToggle.IsChecked = AnimationRecordService.IsRecording;
            }
            finally
            {
                updatingTransport = false;
            }

            if (DataContext is AnimationWindowViewModel viewModel)
                viewModel.Title = string.IsNullOrWhiteSpace(sequence.Name) ? "Animation" : sequence.Name;
            UpdateTimecode();
            dopeSheet.RebuildRows();
            timeline.InvalidateVisual();
            dopeSheet.InvalidateVisual();
        }

        private void RefreshWorldBinding()
        {
            if (sequence == null) return;
            World? resolved = AnimationWorkspace.ResolveWorld(sequence);
            if (ReferenceEquals(resolved, world)) return;
            world = resolved;
            timeline.World = world;
            dopeSheet.World = world;
            AnimationWorkspace.SyncServices();
        }

        // ============================== transport ================================

        private void TogglePlayMode()
        {
            if (EngineCore.IsInPlayMode)
            {
                EngineCore.ExitPlayMode();
                return;
            }
            if (sequence == null) return;

            RefreshWorldBinding();
            // The shared play state starts from the artist's playhead. If it sits outside the
            // in/out range, playback starts at the in point instead.
            if (sequence.Playhead < sequence.InPoint || sequence.Playhead >= sequence.OutPoint)
                sequence.SetPlayhead(sequence.InPoint);
            EngineCore.EnterPlayMode();
            UpdateTransportUi();
            UpdateTimecode();
        }

        private void TogglePause()
        {
            if (!EngineCore.IsInPlayMode) return;
            if (EngineCore.IsPaused) EngineCore.Resume();
            else EngineCore.Pause();
            UpdateTransportUi();
        }

        private void StepFrames(int frames)
        {
            if (sequence == null) return;
            if (EngineCore.IsInPlayMode)
            {
                if (!EngineCore.IsPaused) EngineCore.Pause();
                AnimationPlaybackSystem.Step(sequence, world, frames);
            }
            else
            {
                timeline.SetPlayhead(sequence.Playhead + (frames * sequence.FrameDuration));
                timeline.State.EnsureVisible(sequence.Playhead, Math.Max(1, timeline.Bounds.Width - AnimationTimelineState.HeaderWidth));
            }
            OnPlayheadMoved();
            UpdateTransportUi();
        }

        private void SeekToRangeEdge(bool start)
        {
            if (sequence == null) return;
            float time = start ? sequence.InPoint : sequence.OutPoint;
            if (EngineCore.IsInPlayMode)
            {
                AnimationPlaybackSystem.Seek(sequence, world, time);
                if (!EngineCore.IsPaused) EngineCore.Pause();
            }
            else
            {
                timeline.SetPlayhead(time);
            }
            OnPlayheadMoved();
        }

        private void UpdateTransportUi()
        {
            if (playIcon == null) return;
            bool playing = EngineCore.IsInPlayMode;
            bool paused = EngineCore.IsPaused;

            playIcon.Kind = playing ? MaterialIconKind.Stop : MaterialIconKind.Play;
            playIcon.Foreground = EditorColor.FromRGB(
                (byte)(playing ? 224 : 154), (byte)(playing ? 108 : 205), (byte)(playing ? 80 : 50));
            pauseIcon.Kind = playing && !paused ? MaterialIconKind.Pause : MaterialIconKind.Play;
            pauseIcon.Foreground = EditorColor.FromRGB((byte)230, (byte)168, (byte)80);
            pauseButton.IsEnabled = playing;
            sequenceCombo.IsEnabled = !playing;

            updatingTransport = true;
            try
            {
                snapToggle.IsChecked = timeline.SnapEnabled;
                recordToggle.IsChecked = AnimationRecordService.IsRecording;
                if (sequence != null) loopToggle.IsChecked = sequence.Loop;
            }
            finally
            {
                updatingTransport = false;
            }
        }

        private void UpdateTimecode()
        {
            if (sequence == null)
            {
                timecodeText.Text = "--:--:--:--";
                fpsText.Text = string.Empty;
                return;
            }
            timecodeText.Text = $"{sequence.FormatTime(sequence.Playhead)}  /  {sequence.FormatTime(sequence.OutPoint)}";
            fpsText.Text = $"{sequence.FramesPerSecond:0.##} fps  ·  {sequence.OutputWidth}×{sequence.OutputHeight}";
        }

        private void OnUiTick()
        {
            if (!attached) return;
            if (EngineCore.IsInPlayMode)
            {
                UpdateTransportUi();
                UpdateTimecode();
                if (sequence != null)
                    timeline.State.EnsureVisible(sequence.Playhead,
                        Math.Max(1, timeline.Bounds.Width - AnimationTimelineState.HeaderWidth));
                timeline.InvalidateVisual();
                dopeSheet.RefreshPlayhead();
            }
        }

        // =============================== events ==================================

        private void OnPlayheadMoved()
        {
            if (!attached || sequence == null) return;
            if (EngineCore.IsInPlayMode)
            {
                AnimationPlaybackSystem.Seek(sequence, world, sequence.Playhead);
            }
            else if (preview.Sequence == sequence)
            {
                preview.Seek(sequence.Playhead);
            }
            else
            {
                preview.Show(sequence, world);
            }

            UpdateTimecode();
            dopeSheet.RefreshPlayhead();
            timeline.InvalidateVisual();
        }

        private void OnTimelineSelectionChanged()
        {
            AnimationClip? clip = timeline.SelectedClips.FirstOrDefault();
            AnimationTrack? track = clip == null ? timeline.SelectedTrack : FindTrackOf(clip);
            dopeSheet.SetClip(clip, track);
            dopeSheet.World = world;
            RebuildCurveChannels();
            UpdateClipLabel();
        }

        private void OnClipActivated(AnimationClip clip)
        {
            SetKeyPane(KeyPane.DopeSheet);
            dopeSheet.SetClip(clip, FindTrackOf(clip));
        }

        private void OnDopeSelectionChanged()
        {
            if (keyPane == KeyPane.Curves && dopeSheet.SelectedChannel != null)
            {
                CurveChannelItem? match = curveChannels.FirstOrDefault(item =>
                    ReferenceEquals(item.Channel, dopeSheet.SelectedChannel));
                if (match != null)
                {
                    suppressChannelSelection = true;
                    channelCombo.SelectedItem = match;
                    suppressChannelSelection = false;
                    LoadCurve(match);
                }
            }
            UpdateClipLabel();
        }

        private void OnCurveRequested(AnimationProperty property, AnimationChannel channel)
        {
            // SetKeyPane already forwards a dope-sheet selection into OpenCurvesForSelection;
            // re-entering it from here would recurse when the user switches to the Curves pane
            // with a dope-sheet row selected.
            if (keyPane != KeyPane.Curves) SetKeyPane(KeyPane.Curves);
            CurveChannelItem? match = curveChannels.FirstOrDefault(item =>
                ReferenceEquals(item.Channel, channel));
            if (match == null) return;
            suppressChannelSelection = true;
            channelCombo.SelectedItem = match;
            suppressChannelSelection = false;
            LoadCurve(match);
        }

        private void OnModelEdited()
        {
            if (sequence == null) return;
            AnimationWorkspace.NotifyChanged();
            if (!EngineCore.IsInPlayMode && preview.HasSnapshot) preview.Refresh();
            timeline.InvalidateVisual();
            dopeSheet.RebuildRows();
            dopeSheet.InvalidateVisual();
            RebuildCurveChannels();
            UpdateTimecode();
        }

        private void OnPlayModeChanged(bool inPlayMode)
        {
            if (!Dispatcher.UIThread.CheckAccess())
            {
                Dispatcher.UIThread.Post(() => OnPlayModeChanged(inPlayMode));
                return;
            }
            UpdateTransportUi();
            if (!inPlayMode && sequence != null && attached)
            {
                // Stop is a rewind: return to the start of the playback range unless the user
                // turned that off in Settings > Animation Settings.
                if (EditorSettings.Instance.ResetPlayheadOnStop)
                    sequence.SetPlayhead(sequence.InPoint);

                preview.Show(sequence, world);
                UpdateTimecode();
                timeline.InvalidateVisual();
                dopeSheet.RefreshPlayhead();
                SetStatus($"Stopped at {sequence.FormatTime(sequence.Playhead)}.");
            }
            else if (inPlayMode)
            {
                SetStatus(EngineCore.IsPaused ? "Paused." : "Playing sequence.");
            }
        }

        private void OnPauseChanged(bool isPaused)
        {
            if (!Dispatcher.UIThread.CheckAccess())
            {
                Dispatcher.UIThread.Post(() => OnPauseChanged(isPaused));
                return;
            }
            UpdateTransportUi();
            if (EngineCore.IsInPlayMode)
                SetStatus(isPaused ? "Paused." : "Playing sequence.");
        }

        private void OnPlayModeEntering()
        {
            if (!Dispatcher.UIThread.CheckAccess())
            {
                Dispatcher.UIThread.Post(OnPlayModeEntering);
                return;
            }
            preview.Hide();
            FlushCurveEdit();
        }

        private void OnUndoStateRestored()
        {
            if (!Dispatcher.UIThread.CheckAccess())
            {
                Dispatcher.UIThread.Post(OnUndoStateRestored);
                return;
            }
            if (sequence == null) return;
            timeline.RefreshAfterUndo();
            AnimationClip? clip = timeline.SelectedClips.FirstOrDefault();
            dopeSheet.SetClip(clip, clip == null ? null : FindTrackOf(clip));
            dopeSheet.RefreshAfterUndo();
            RebuildCurveChannels();
            // A scene-edit command fired by the transform gizmo raises this event before
            // auto-key has recorded the new pose. Re-applying the old curve here would
            // overwrite the drag, so the recording service suspends that one refresh.
            if (!EngineCore.IsInPlayMode && preview.HasSnapshot &&
                !AnimationRecordService.IsPreviewRefreshSuspended)
                preview.Refresh();
            RefreshSequenceUi();
            UpdateTimecode();
            SetStatus("Undo state restored.");
        }

        private void OnSequencesChanged()
        {
            if (!attached) return;
            RefreshSequenceCombo();
            if (ReferenceEquals(AnimationWorkspace.Active, sequence))
            {
                // Another animation window (or the recording service) edited the sequence this
                // window shows; repaint from the live model rather than keeping a stale view.
                RefreshWorldBinding();
                timeline.InvalidateVisual();
                dopeSheet.RebuildRows();
                dopeSheet.InvalidateVisual();
                RefreshSequenceUi();
                return;
            }
            AnimationSequence? active = AnimationWorkspace.EnsureActive();
            if (!ReferenceEquals(active, sequence)) BindSequence(active);
        }

        private void OnWorkspaceActiveChanged(AnimationSequence? active)
        {
            if (!attached) return;
            if (active != null && !ReferenceEquals(active, sequence)) BindSequence(active);
        }

        private void OnRecordingChanged()
        {
            if (!Dispatcher.UIThread.CheckAccess())
            {
                Dispatcher.UIThread.Post(OnRecordingChanged);
                return;
            }
            updatingTransport = true;
            try
            {
                recordToggle.IsChecked = AnimationRecordService.IsRecording;
            }
            finally
            {
                updatingTransport = false;
            }
            SetStatus(AnimationRecordService.IsRecording
                ? "Auto-key on: edits to bound component fields write keys at the playhead."
                : "Auto-key off.");
        }

        private void OnFieldRecorded()
        {
            if (!Dispatcher.UIThread.CheckAccess())
            {
                Dispatcher.UIThread.Post(OnFieldRecorded);
                return;
            }
            timeline.InvalidateVisual();
            dopeSheet.RebuildRows();
            dopeSheet.InvalidateVisual();
            UpdateTimecode();
            SetStatus($"Recorded key at {sequence?.FormatTime(sequence.Playhead)}.");
        }

        private void OnWorldsChanged()
        {
            if (!attached) return;
            RefreshWorldBinding();
        }

        private void OnRootKeyDown(object? sender, KeyEventArgs e)
        {
            if (e.Key != Key.Space || e.Handled) return;
            // Leave Space to controls that use it themselves (text entry, buttons, dropdowns)
            // so the window shortcut never steals activation from a focused control.
            if (e.Source is TextBox or ComboBox or Button or ToggleButton or Slider) return;
            TogglePlayMode();
            e.Handled = true;
        }

        private void ToggleSnap()
        {
            bool next = !timeline.SnapEnabled;
            timeline.SnapEnabled = next;
            updatingTransport = true;
            try
            {
                snapToggle.IsChecked = next;
            }
            finally
            {
                updatingTransport = false;
            }
            SetStatus(next ? "Snapping on." : "Snapping off.");
        }

        // ============================== key pane =================================

        private void SetKeyPane(KeyPane pane)
        {
            keyPane = pane;
            dopeTab.IsChecked = pane == KeyPane.DopeSheet;
            curvesTab.IsChecked = pane == KeyPane.Curves;
            dopeSheet.IsVisible = pane == KeyPane.DopeSheet;
            curveHost.IsVisible = pane == KeyPane.Curves;
            channelCombo.IsVisible = pane == KeyPane.Curves;
            if (pane == KeyPane.Curves)
            {
                RebuildCurveChannels();
                if (dopeSheet.SelectedChannel != null) OpenCurvesForSelection();
                else if (channelCombo.SelectedItem == null && curveChannels.Count > 0)
                {
                    channelCombo.SelectedItem = curveChannels[0];
                }
                curveEmptyText.IsVisible = curveChannel == null;
                if (curveChannel == null)
                {
                    curveEmptyText.Text = curveChannels.Count == 0
                        ? "Select an animated channel to edit its curve."
                        : "Select a channel to edit its curve.";
                }
            }
        }

        private void OpenCurvesForSelection()
        {
            if (dopeSheet.SelectedChannel != null)
            {
                OnCurveRequested(dopeSheet.SelectedProperty!, dopeSheet.SelectedChannel);
                return;
            }
            if (curveChannels.Count > 0)
            {
                channelCombo.SelectedItem = curveChannels[0];
            }
            else
            {
                SetStatus("Select an animated channel (or add an animated property) first.");
            }
        }

        private void RebuildCurveChannels()
        {
            AnimationProperty? selectedProperty = curveProperty;
            AnimationChannel? selectedChannel = curveChannel;
            string? selectedClipId = curveClipId;
            curveChannels.Clear();

            AnimationClip? clip = CurrentCurveClip();
            if (clip != null)
            {
                foreach (AnimationProperty property in clip.Properties)
                    foreach (AnimationChannel channel in property.Channels)
                        curveChannels.Add(new CurveChannelItem(property, channel));
            }

            suppressChannelSelection = true;
            channelCombo.ItemsSource = curveChannels.ToList();
            CurveChannelItem? restore = FindCurveChannel(selectedClipId, selectedProperty, selectedChannel);
            channelCombo.SelectedItem = restore;
            suppressChannelSelection = false;

            if (restore != null)
            {
                LoadCurve(restore);
            }
            else
            {
                // The old channel reference is gone: the clip switched, or undo replaced the
                // clip's property/channel instances. Never keep editing the detached curve;
                // clear the selection and disable the canvas until a live channel is chosen.
                curveProperty = null;
                curveChannel = null;
                curveClipId = null;
                ClearCurveCanvas();
            }

            curveEmptyText.IsVisible = restore == null;
            if (restore == null)
            {
                curveEmptyText.Text = curveChannels.Count == 0
                    ? "Select an animated channel to edit its curve."
                    : "Select a channel to edit its curve.";
            }
        }

        /// <summary>Clip whose channels the Curves pane currently lists.</summary>
        private AnimationClip? CurrentCurveClip() =>
            timeline.SelectedClips.FirstOrDefault() ?? dopeSheet.ActiveClip;

        /// <summary>
        /// Finds the live equivalent of a previous curve selection. Undo replaces property
        /// and channel instances when a snapshot is copied back into the sequence, so the
        /// match uses clip ID plus property/channel identity; a clip switch has no match and
        /// clears the editor instead of editing a channel from the previous clip.
        /// </summary>
        private CurveChannelItem? FindCurveChannel(string? clipId, AnimationProperty? property,
            AnimationChannel? channel)
        {
            if (property == null || channel == null) return null;

            CurveChannelItem? live = curveChannels.FirstOrDefault(item =>
                ReferenceEquals(item.Channel, channel));
            if (live != null) return live;

            AnimationClip? clip = CurrentCurveClip();
            if (clip == null || string.IsNullOrEmpty(clipId) ||
                !string.Equals(clip.Id, clipId, StringComparison.Ordinal))
            {
                return null;
            }

            return curveChannels.FirstOrDefault(item =>
                string.Equals(item.Property.ComponentType, property.ComponentType, StringComparison.Ordinal) &&
                string.Equals(item.Property.FieldName, property.FieldName, StringComparison.Ordinal) &&
                item.Channel.Index == channel.Index &&
                string.Equals(item.Channel.Name, channel.Name, StringComparison.Ordinal));
        }

        /// <summary>True when the track owning the edited curve is locked.</summary>
        private bool IsCurveTrackLocked()
        {
            AnimationClip? clip = CurrentCurveClip();
            if (clip == null) return false;
            return (FindTrackOf(clip) ?? dopeSheet.Track)?.Locked == true;
        }

        /// <summary>True when the curve selection still points at a live channel in the clip.</summary>
        private bool IsCurveChannelLive()
        {
            if (curveChannel == null) return false;
            AnimationClip? clip = CurrentCurveClip();
            if (clip == null || string.IsNullOrEmpty(curveClipId) ||
                !string.Equals(clip.Id, curveClipId, StringComparison.Ordinal))
            {
                return false;
            }

            foreach (AnimationProperty property in clip.Properties)
                foreach (AnimationChannel channel in property.Channels)
                    if (ReferenceEquals(channel, curveChannel)) return true;
            return false;
        }

        private void ClearCurveChannels()
        {
            curveChannels.Clear();
            curveChannel = null;
            curveProperty = null;
            curveClipId = null;
            ClearCurveCanvas();
        }

        private void ClearCurveCanvas()
        {
            curveCanvas.SetCurve(new Curve(), frame: false);
            curveCanvas.IsEnabled = false;
            curveCanvas.IsHitTestVisible = false;
        }

        private void LoadCurve(CurveChannelItem item)
        {
            FlushCurveEdit();
            curveProperty = item.Property;
            curveChannel = item.Channel;
            curveClipId = CurrentCurveClip()?.Id;
            curveEmptyText.IsVisible = false;
            // A locked track is read-only: its curve can be inspected, but the canvas must
            // not accept key edits.
            bool locked = IsCurveTrackLocked();
            curveCanvas.IsEnabled = !locked;
            curveCanvas.IsHitTestVisible = !locked;
            curveCanvas.SetCurve(item.Channel.Curve.Clone(), frame: true);
            UpdateClipLabel();
        }

        private void OnCurveEdited(object? sender, CurveChangedEventArgs e)
        {
            if (curveChannel == null || sequence == null || editSession == null) return;
            if (!IsCurveChannelLive())
            {
                // The canvas still held a curve for a channel that is no longer part of the
                // live clip. Drop the stale reference and rebuild rather than writing into a
                // detached channel object.
                RebuildCurveChannels();
                return;
            }
            if (IsCurveTrackLocked())
            {
                SetStatus("Track is locked.");
                RebuildCurveChannels();
                return;
            }
            editSession.Begin();
            curveChannel.Curve.PreWrapMode = e.Curve.PreWrapMode;
            curveChannel.Curve.PostWrapMode = e.Curve.PostWrapMode;
            curveChannel.Curve.SetKeys(e.Curve.Keys);
            pendingCurveEdit = true;
            curveCommitTimer?.Stop();
            curveCommitTimer?.Start();

            if (!EngineCore.IsInPlayMode && preview.HasSnapshot) preview.Refresh();
            timeline.InvalidateVisual();
            dopeSheet.InvalidateVisual();
        }

        private void FlushCurveEdit()
        {
            if (!pendingCurveEdit) return;
            pendingCurveEdit = false;
            curveCommitTimer?.Stop();
            bool changed = editSession?.Commit("Edit curve") ?? false;
            if (changed) OnModelEdited();
        }

        // =============================== sequence ops ============================

        private async void OpenSequenceSettings()
        {
            if (sequence == null) return;
            if (EngineCore.IsInPlayMode)
            {
                SetStatus("Stop playback before changing sequence settings.");
                return;
            }
            if (TopLevel.GetTopLevel(this) is not Window owner) return;

            SequenceSettingsDialog dialog = new(sequence);
            AnimationSequence? edited = await dialog.ShowDialog<AnimationSequence?>(owner);
            if (edited == null || sequence == null) return;

            editSession?.Begin();
            sequence.Name = edited.Name;
            sequence.FramesPerSecond = edited.FramesPerSecond;
            sequence.Duration = edited.Duration;
            sequence.OutPoint = Math.Min(edited.OutPoint, edited.Duration);
            sequence.Loop = edited.Loop;
            sequence.TimeDisplay = edited.TimeDisplay;
            sequence.OutputWidth = edited.OutputWidth;
            sequence.OutputHeight = edited.OutputHeight;
            sequence.Normalize();
            editSession?.Commit("Sequence settings");

            RefreshSequenceCombo();
            RefreshSequenceUi();
            timeline.FrameAll();
            OnModelEdited();
            SetStatus("Sequence settings updated.");
        }

        private void ShowSequenceActions()
        {
            if (sequence == null) return;
            if (EngineCore.IsInPlayMode)
            {
                SetStatus("Stop playback before changing sequences.");
                return;
            }
            ContextMenu menu = EditorMenus.Create();
            menu.Items.Add(EditorMenus.HeaderItem("Duplicate Sequence", MaterialIconKind.ContentDuplicate,
                () =>
                {
                    AnimationSequence copy = AnimationWorkspace.DuplicateSequence(sequence);
                    RefreshSequenceCombo();
                    BindSequence(copy);
                }));
            menu.Items.Add(EditorMenus.HeaderItem("Sequence Settings...", MaterialIconKind.Cog,
                OpenSequenceSettings));
            menu.Items.Add(new Separator());
            menu.Items.Add(EditorMenus.HeaderItem("Delete Sequence", MaterialIconKind.Delete,
                DeleteActiveSequence, EditorColor.FromRGB(220, 120, 110)));
            menu.Placement = PlacementMode.BottomEdgeAlignedRight;
            // Anchor the menu to its toolbar button, not to the whole Animation window.
            // The latter placed it below the bottom dock (off-screen when the editor is
            // maximised), which made Delete Sequence unreachable.
            sequenceActionsMenu = menu;
            menu.Closed += (_, _) =>
            {
                if (ReferenceEquals(sequenceActionsMenu, menu)) sequenceActionsMenu = null;
            };
            menu.PlacementTarget = sequenceActionsButton;
            menu.Open(sequenceActionsButton);
        }

        private async void DeleteActiveSequence()
        {
            if (sequence == null) return;
            if (EngineCore.IsInPlayMode)
            {
                SetStatus("Stop playback before deleting a sequence.");
                return;
            }
            if (TopLevel.GetTopLevel(this) is not Window owner) return;

            ConfirmationDialog confirm = new("Delete Sequence",
                $"Delete sequence \"{sequence.Name}\" and its animation? This cannot be undone.");
            if (!await confirm.ShowDialog<bool>(owner)) return;

            AnimationSequence removed = sequence;
            preview.Hide();
            AnimationWorkspace.RemoveSequence(removed);
            AnimationSequence active = AnimationWorkspace.EnsureActive();
            RefreshSequenceCombo();
            BindSequence(active);
            SetStatus($"Deleted sequence \"{removed.Name}\".");
        }

        // ================================ helpers ================================

        private AnimationTrack? FindTrackOf(AnimationClip clip) =>
            sequence?.Tracks.FirstOrDefault(track => track.Clips.Contains(clip));

        private void UpdateClipLabel()
        {
            AnimationClip? clip = dopeSheet.ActiveClip;
            string? channel = dopeSheet.SelectedChannel?.DisplayName;
            clipLabel.Text = clip == null
                ? string.Empty
                : channel == null
                    ? $"Clip: {clip.Name}"
                    : $"Clip: {clip.Name}  ·  {channel}";
        }

        private void SetStatus(string message, bool transient = true)
        {
            if (statusText == null) return;
            statusText.Text = message;
            if (!transient) return;
            statusTimer?.Stop();
            statusTimer?.Start();
        }
    }
}
