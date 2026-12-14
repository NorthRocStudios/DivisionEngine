//
// Copyright (c) 2025-2026 Rex Woodfield and Division Engine contributors
//
// This file is part of Division Engine and is subject to the terms
// of the MIT License. See the LICENSE file in the project root
// for full license terms.
//
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using DivisionEngine.Components.SDFs.Effects;
using DivisionEngine.Editor.Undo;
using DivisionEngine.Rendering;
using Material.Icons;
using Material.Icons.Avalonia;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace DivisionEngine.Editor.Editing
{
    /// <summary>
    /// Inspector for <see cref="PostProcessing"/> that keeps the built-in settings and
    /// merges the camera's custom post-process components into one ordered list.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Custom effects remain ordinary ECS components on the camera entity. This editor
    /// is presentation only: it hides them from the normal component card list, shows
    /// each effect's settings inside the PostProcessing card, and adds/removes/reorders
    /// the components through the undo stack.
    /// </para>
    /// <para>
    /// The add menu is populated from <see cref="CustomPostProcessRegistry"/>, so new
    /// effect scripts appear as soon as the project compiles without restarting the
    /// editor.
    /// </para>
    /// </remarks>
    [CustomComponentEditor(typeof(PostProcessing))]
    public sealed class PostProcessingEditor : IComponentEditor
    {
        private static readonly FieldInfo EnabledField =
            typeof(CustomPostProcessComponent).GetField(nameof(CustomPostProcessComponent.enabled))!;

        private static readonly FieldInfo SortOrderField =
            typeof(CustomPostProcessComponent).GetField(nameof(CustomPostProcessComponent.sortOrder))!;

        /// <inheritdoc/>
        public Control BuildEditor(ComponentEditorContext context)
        {
            StackPanel root = new()
            {
                Margin = new Thickness(8, 4, 4, 8),
                Spacing = 1,
            };

            // The built-in settings are grouped into collapsible [Foldout] cards so the
            // long effect list stays compact; custom effects follow outside those groups.
            root.Children.Add(context.BuildFieldGroups(context.GetEditableFields()));
            root.Children.Add(BuildCustomEffectsSection(context));
            return root;
        }

        #region customEffectsSection

        private Control BuildCustomEffectsSection(ComponentEditorContext context)
        {
            StackPanel section = new()
            {
                Margin = new Thickness(0, 18, 0, 0),
                Spacing = 4,
            };

            section.Children.Add(new Border
            {
                Height = 1,
                Background = EditorColor.FromRGB(68, 68, 68),
                Margin = new Thickness(0, 0, 0, 6),
            });

            Grid header = new()
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            };

            TextBlock title = new()
            {
                Text = "Custom Post Process Effects",
                FontSize = 14,
                FontWeight = FontWeight.Bold,
                Foreground = Brushes.White,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(title, 0);

            Button addButton = new()
            {
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 4,
                    Children =
                    {
                        new MaterialIcon { Kind = MaterialIconKind.Plus, Width = 14, Height = 14 },
                        new TextBlock { Text = "Add Effect", VerticalAlignment = VerticalAlignment.Center, FontSize = 12 },
                    },
                },
                Classes = { "menu-btn" },
                Padding = new Thickness(8, 2, 8, 2),
                VerticalAlignment = VerticalAlignment.Center,
            };
            addButton.Click += (_, _) =>
            {
                Flyout? flyout = null;
                flyout = new Flyout
                {
                    Placement = PlacementMode.Bottom,
                    ShowMode = FlyoutShowMode.Standard,
                    Content = BuildAddEffectMenu(context, () => flyout?.Hide()),
                };
                flyout.ShowAt(addButton);
            };
            Grid.SetColumn(addButton, 1);

            header.Children.Add(title);
            header.Children.Add(addButton);
            section.Children.Add(header);

            IReadOnlyList<string> diagnostics = CustomPostProcessRegistry.Diagnostics;
            if (diagnostics.Count > 0)
            {
                foreach (string diagnostic in diagnostics)
                {
                    section.Children.Add(new TextBlock
                    {
                        Text = diagnostic,
                        FontSize = 11,
                        Foreground = EditorColor.FromRGB(232, 164, 92),
                        TextWrapping = TextWrapping.Wrap,
                    });
                }
            }

            List<CustomPostProcessComponent> effects = GetEffects(context.World, context.EntityId);
            if (effects.Count == 0)
            {
                section.Children.Add(new TextBlock
                {
                    Text = "No custom effects on this camera. Add one with the button above, or create a " +
                           "[CustomPostProcess] component script in the project.",
                    FontSize = 11,
                    FontStyle = FontStyle.Italic,
                    Foreground = EditorColor.FromRGB(148, 148, 148),
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 4, 0, 0),
                });
            }
            else
            {
                for (int i = 0; i < effects.Count; i++)
                    section.Children.Add(BuildEffectCard(context, effects[i], i, effects.Count));
            }

            return section;
        }

        private Control BuildEffectCard(
            ComponentEditorContext context,
            CustomPostProcessComponent effect,
            int index,
            int count)
        {
            CustomPostProcessEffectInfo? info = CustomPostProcessRegistry.GetEffectInfo(effect.GetType());
            string displayName = info?.DisplayName
                ?? CustomPostProcessRegistry.FormatDisplayName(
                    effect.GetType(), explicitName: null, stripShaderSuffix: false);

            StackPanel content = new() { Spacing = 2 };

            // Enabled toggle + position controls, on one compact row.
            Grid toolbar = new() { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto") };

            CheckBox enabled = new()
            {
                Content = "Enabled",
                IsChecked = effect.enabled,
                FontSize = 12,
                Foreground = EditorColor.FromRGB(200, 200, 200),
                VerticalAlignment = VerticalAlignment.Center,
            };
            enabled.IsCheckedChanged += (_, _) =>
                context.SetFieldValue(effect, EnabledField, enabled.IsChecked == true);
            Grid.SetColumn(enabled, 0);
            toolbar.Children.Add(enabled);

            TextBlock position = new()
            {
                Text = $"{index + 1} / {count}",
                FontSize = 11,
                Foreground = EditorColor.FromRGB(148, 148, 148),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 4, 0),
            };
            Grid.SetColumn(position, 1);
            toolbar.Children.Add(position);

            Button moveUp = CreateIconButton(MaterialIconKind.ArrowUp, "Move earlier in the chain");
            moveUp.IsEnabled = index > 0;
            moveUp.Click += (_, _) => MoveEffect(context, effect, -1);
            Grid.SetColumn(moveUp, 2);
            toolbar.Children.Add(moveUp);

            Button moveDown = CreateIconButton(MaterialIconKind.ArrowDown, "Move later in the chain");
            moveDown.IsEnabled = index < count - 1;
            moveDown.Click += (_, _) => MoveEffect(context, effect, +1);
            Grid.SetColumn(moveDown, 3);
            toolbar.Children.Add(moveDown);

            content.Children.Add(toolbar);

            if (info is null)
            {
                content.Children.Add(new TextBlock
                {
                    Text = "This component is not linked to a registered [CustomPostProcess] shader. " +
                           "Recompile scripts so the effect registry picks it up.",
                    FontSize = 11,
                    Foreground = EditorColor.FromRGB(232, 108, 108),
                    TextWrapping = TextWrapping.Wrap,
                });
            }
            else
            {
                TextBlock shaderLabel = new()
                {
                    Text = $"Shader: {info.ShaderType.Name}",
                    FontSize = 10,
                    Foreground = EditorColor.FromRGB(120, 120, 120),
                    Margin = new Thickness(0, 0, 0, 2),
                };
                content.Children.Add(shaderLabel);

                string? shaderError = CustomPostProcessRegistry.GetShaderError(info.ShaderTypeName);
                if (!string.IsNullOrEmpty(shaderError))
                {
                    content.Children.Add(new TextBlock
                    {
                        Text = $"Shader error: {shaderError}",
                        FontSize = 11,
                        Foreground = EditorColor.FromRGB(232, 108, 108),
                        TextWrapping = TextWrapping.Wrap,
                        Margin = new Thickness(0, 2, 0, 4),
                    });
                }
            }

            foreach (FieldInfo field in ComponentEditorContext.GetEditableFields(effect.GetType()))
            {
                if (field.Name == nameof(CustomPostProcessComponent.enabled) ||
                    field.Name == nameof(CustomPostProcessComponent.sortOrder))
                {
                    continue;
                }

                Control? editor = context.BuildFieldEditor(field, effect);
                if (editor != null) content.Children.Add(editor);
            }

            return context.BuildCard(
                displayName,
                MaterialIconKind.Image,
                content,
                onRemove: () => context.RemoveComponent(effect),
                cardKey: $"CustomPP_{effect.GetType().FullName}_{context.EntityId}");
        }

        private static Button CreateIconButton(MaterialIconKind icon, string tooltip)
        {
            Button button = new()
            {
                Classes = { "icon-btn" },
                Content = new MaterialIcon { Kind = icon, Width = 14, Height = 14 },
                Padding = new Thickness(4),
                VerticalAlignment = VerticalAlignment.Center,
            };
            ToolTip.SetTip(button, tooltip);
            return button;
        }

        private static void MoveEffect(
            ComponentEditorContext context,
            CustomPostProcessComponent effect,
            int delta)
        {
            List<CustomPostProcessComponent> effects = GetEffects(context.World, context.EntityId);
            int index = effects.IndexOf(effect);
            if (index < 0) return;

            int target = index + delta;
            if (target < 0 || target >= effects.Count) return;

            (effects[index], effects[target]) = (effects[target], effects[index]);

            List<(Type ComponentType, int OldOrder, int NewOrder)> changes = [];
            for (int i = 0; i < effects.Count; i++)
            {
                int newOrder = i * 10;
                if (effects[i].sortOrder == newOrder) continue;
                changes.Add((effects[i].GetType(), effects[i].sortOrder, newOrder));
            }

            if (changes.Count > 0)
                UndoManager.Execute(new ReorderCustomPostProcessCommand(context.EntityId, changes, context.World));

            context.RefreshEntity();
        }

        private static List<CustomPostProcessComponent> GetEffects(World? world, uint entityId)
        {
            List<CustomPostProcessComponent> effects = [];
            if (world is null || !world.EntityExists(entityId)) return effects;

            foreach (IComponent component in world.GetAllComponents(entityId))
            {
                if (component is not CustomPostProcessComponent effect) continue;
                if (!CustomPostProcessRegistry.IsCustomPostProcessComponent(component.GetType())) continue;
                effects.Add(effect);
            }

            if (effects.Count > 1) effects.Sort(CustomPostProcessRegistry.CompareEffects);
            return effects;
        }

        #endregion

        #region addEffectMenu

        private static Control BuildAddEffectMenu(ComponentEditorContext context, Action closeMenu)
        {
            StackPanel panel = new() { Spacing = 1, MinWidth = 260 };
            panel.Children.Add(new TextBlock
            {
                Text = "Add Custom Post Process",
                FontSize = 11,
                FontWeight = FontWeight.Bold,
                Foreground = EditorColor.FromRGB(148, 148, 148),
                Margin = new Thickness(8, 4, 8, 4),
            });

            World? world = context.World;
            List<CustomPostProcessEffectInfo> available = [];
            foreach (CustomPostProcessEffectInfo info in CustomPostProcessRegistry.Effects)
            {
                // Match by full type name: after a recompile without a world reload the
                // live component still has the previous script assembly's Type object.
                if (world != null && HasEffectOnEntity(world, context.EntityId, info.ComponentTypeName))
                    continue;
                available.Add(info);
            }

            available.Sort((a, b) =>
            {
                int compare = a.Order.CompareTo(b.Order);
                return compare != 0
                    ? compare
                    : string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase);
            });

            if (available.Count == 0)
            {
                panel.Children.Add(new TextBlock
                {
                    Text = CustomPostProcessRegistry.Effects.Count == 0
                        ? "No custom effects found. Create a [CustomPostProcess] component script and " +
                          "shader, then let the project compile."
                        : "Every registered effect is already on this camera.",
                    FontSize = 11,
                    Foreground = EditorColor.FromRGB(148, 148, 148),
                    TextWrapping = TextWrapping.Wrap,
                    MaxWidth = 260,
                    Margin = new Thickness(8, 4, 8, 8),
                });
                return panel;
            }

            foreach (CustomPostProcessEffectInfo info in available)
            {
                Button button = new()
                {
                    Content = new StackPanel
                    {
                        Spacing = 1,
                        Children =
                        {
                            new TextBlock { Text = info.DisplayName, FontSize = 12 },
                            new TextBlock
                            {
                                Text = info.ShaderType.Name,
                                FontSize = 10,
                                Foreground = EditorColor.FromRGB(128, 128, 128),
                            },
                        },
                    },
                    Classes = { "menu-btn" },
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    MinWidth = 260,
                };

                if (!string.IsNullOrEmpty(info.Description))
                    ToolTip.SetTip(button, info.Description);

                button.Click += (_, _) =>
                {
                    try
                    {
                        if (Activator.CreateInstance(info.ComponentType) is not CustomPostProcessComponent effect)
                        {
                            Debug.Error($"Could not create custom post-process component '{info.ComponentTypeName}'");
                            return;
                        }

                        List<CustomPostProcessComponent> existing = GetEffects(context.World, context.EntityId);
                        effect.sortOrder = existing.Count == 0
                            ? 0
                            : existing.Max(e => e.sortOrder) + 10;

                        closeMenu();
                        context.AddComponent(effect);
                    }
                    catch (Exception ex)
                    {
                        Debug.Error($"Could not add custom post-process effect '{info.DisplayName}'", ex);
                    }
                };

                panel.Children.Add(button);
            }

            return panel;
        }

        private static bool HasEffectOnEntity(World world, uint entityId, string componentTypeName)
        {
            foreach (IComponent component in world.GetAllComponents(entityId))
            {
                if (string.Equals(component.GetType().FullName, componentTypeName, StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        #endregion
    }
}
