using System.Numerics;
using Missum.Core.Models;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;

namespace Missum.App.Pages;

public sealed partial class NativeAssistantPage
{
    private const float ComposerGlassRadius = 26f;
    private const float PaneGlassRadius = 20f;
    private GlassLights? _composerGlassLights;
    private GlassLights? _sidebarGlassLights;
    private GlassLights? _inspectorGlassLights;
    private Thickness _conversationGlassBasePadding;

    /// <summary>
    /// Liquid Glass chrome (startup decision, applies after a restart): the sidebar and
    /// inspector float as rounded native glass panes, and the composer floats over the
    /// conversation so messages scroll beneath its glass. Behind the composer, composition
    /// visuals add an accent glow, an accent reflection near the send button
    /// and a top sheen; the composer acrylic frosts them, so the accent shows in the glass.
    /// Without the setting nothing here changes the classic layout.
    /// </summary>
    private void ApplyLiquidGlassChrome()
    {
        if (!App.Current.IsLiquidGlassEnabled) return;
        var pane = GlassResource("MissumGlassPaneBrush");
        var control = GlassResource("MissumGlassControlBrush");
        var input = GlassResource("MissumGlassInputBrush");
        var rim = GlassResource("MissumGlassRimBrush");
        var accentRim = GlassResource("MissumGlassAccentRimBrush");
        if (pane is null || control is null || input is null || rim is null || accentRim is null) return;

        Sidebar.Background = pane;
        // Both sidebars and the composer carry the same gradient rim (bright at the top left, accent at the bottom right).
        Sidebar.BorderBrush = accentRim;
        Sidebar.BorderThickness = new Thickness(1);
        Sidebar.CornerRadius = new CornerRadius(20);
        Sidebar.Margin = new Thickness(10, 10, 4, 10);
        Inspector.Background = pane;
        Inspector.BorderBrush = accentRim;
        Inspector.BorderThickness = new Thickness(1);
        Inspector.CornerRadius = new CornerRadius(20);
        Inspector.Margin = new Thickness(4, 4, 10, 10);
        AssistantFrame.BorderThickness = new Thickness(0);
        ScrollToBottomButton.Background = control;
        ScrollToBottomButton.BorderBrush = rim;

        ComposerSurface.Background = input;
        ComposerSurface.BorderBrush = accentRim;
        ComposerSurface.BorderThickness = new Thickness(1.5);
        MissingProjectNotice.Background = input;
        MissingProjectNotice.BorderBrush = accentRim;
        MissingProjectNotice.BorderThickness = new Thickness(1.5);
        // The composer floats over the conversation: the conversation spans both rows and
        // reserves the composer height as bottom padding, so the last message stays readable.
        Grid.SetRowSpan(ConversationScroll, 2);
        _conversationGlassBasePadding = ConversationScroll.Padding;
        ComposerDock.SizeChanged += (_, _) => UpdateConversationGlassPadding();
        ComposerLightHost.SizeChanged += (_, _) => UpdateComposerGlassLights();
        // The sidebars glow like the composer: from within, out over their rim.
        void UpdatePanes() { UpdateSidebarGlassLights(); UpdateInspectorGlassLights(); }
        Sidebar.SizeChanged += (_, _) => UpdateSidebarGlassLights();
        SidebarLightHost.SizeChanged += (_, _) => UpdateSidebarGlassLights();
        Sidebar.RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => UpdateSidebarGlassLights());
        Inspector.SizeChanged += (_, _) => UpdateInspectorGlassLights();
        InspectorLightHost.SizeChanged += (_, _) => UpdateInspectorGlassLights();
        Inspector.RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => UpdateInspectorGlassLights());
        App.Current.ThemeChanged += (_, _) => DispatcherQueue.TryEnqueue(() => { UpdateComposerGlassLights(); UpdatePanes(); });
    }

    /// <summary>The composer's gradient rim under Liquid Glass while the prompt field is not active; null in the classic look.</summary>
    private static Brush? ComposerGlassRim() =>
        App.Current.IsLiquidGlassEnabled ? GlassResource("MissumGlassAccentRimBrush") : null;

    /// <summary>Horizontal margin of the floating inspector glass pane; 0 without Liquid Glass.</summary>
    private double InspectorGlassMarginWidth =>
        App.Current.IsLiquidGlassEnabled ? Inspector.Margin.Left + Inspector.Margin.Right : 0;

    private static Brush? GlassResource(string key) =>
        Application.Current.Resources.TryGetValue(key, out var value) ? value as Brush : null;

    /// <summary>Glass control surface for code-built chrome (tabs); the solid brush without Liquid Glass.</summary>
    private static Brush GlassControlOr(Brush solid) =>
        App.Current.IsLiquidGlassEnabled && GlassResource("MissumGlassControlBrush") is { } glass ? glass : solid;

    /// <summary>Glass rim for code-built chrome; the given border without Liquid Glass.</summary>
    private static Brush GlassRimOr(Brush border) =>
        App.Current.IsLiquidGlassEnabled && GlassResource("MissumGlassRimBrush") is { } rim ? rim : border;

    private void UpdateConversationGlassPadding()
    {
        var padding = _conversationGlassBasePadding;
        ConversationScroll.Padding = new Thickness(padding.Left, padding.Top, padding.Right,
            padding.Bottom + ComposerDock.ActualHeight + 8);
    }

    private void UpdateComposerGlassLights()
    {
        if (!App.Current.IsLiquidGlassEnabled || _disposed) return;
        var size = new Vector2((float)ComposerLightHost.ActualWidth, (float)ComposerLightHost.ActualHeight);
        if (size.X <= 0 || size.Y <= 0) return;
        _composerGlassLights ??= GlassLights.Create(ComposerLightHost, ComposerGlassRadius, reflection: true);
        _composerGlassLights.Update(Vector2.Zero, size, App.Current.LiquidGlass);
    }

    private void UpdateSidebarGlassLights() => UpdatePaneGlassLights(Sidebar, SidebarLightHost, ref _sidebarGlassLights);

    private void UpdateInspectorGlassLights() => UpdatePaneGlassLights(Inspector, InspectorLightHost, ref _inspectorGlassLights);

    /// <summary>
    /// The composer's glow for a sidebar: the host lies behind the pane and carries the lights at the pane's place
    /// and size, so the glow spills out over the pane's rim and, frosted, shows inside its glass.
    /// </summary>
    private void UpdatePaneGlassLights(FrameworkElement pane, UIElement host, ref GlassLights? lights)
    {
        if (!App.Current.IsLiquidGlassEnabled || _disposed) return;
        var size = new Vector2((float)pane.ActualWidth, (float)pane.ActualHeight);
        var shown = pane.Visibility == Visibility.Visible && size.X > 0 && size.Y > 0;
        if (!shown && lights is null) return;
        lights ??= GlassLights.Create(host, PaneGlassRadius, reflection: false);
        var offset = Vector2.Zero;
        if (shown)
        {
            try
            {
                var point = pane.TransformToVisual(host).TransformPoint(new Windows.Foundation.Point(0, 0));
                offset = new Vector2((float)point.X, (float)point.Y);
            }
            catch (ArgumentException) { shown = false; }
        }
        lights.Update(offset, size, shown ? App.Current.LiquidGlass : null);
    }

    /// <summary>
    /// Composition visuals behind a glass surface (the composer and both sidebars): an accent glow around it,
    /// a sheen along the top and, for the composer, an accent reflection near the send button. No dark lift shadow: its black
    /// ellipse showed as dark rounded streaks in the chat beside and below the composer.
    /// All are radial gradients (no LayerVisual shadows, which clip to the layer and render
    /// black outside their content); the composer acrylic frosts the parts beneath it.
    /// </summary>
    private sealed class GlassLights
    {
        private readonly ContainerVisual _root;
        private readonly CompositionRoundedRectangleGeometry _clipGeometry;
        private readonly (SpriteVisual Visual, CompositionRadialGradientBrush Brush)? _glow;
        // Sidebars: the rim glows inwards, like the accent inside the composer glass. A faint accent fill plus
        // concentric strokes along the rounded rim, each wider and all faint, add up to a light that is strongest on
        // the rim and fades into the pane. Everything is clipped to the pane, so nothing shines outside its border.
        private readonly ShapeVisual? _rimGlow;
        private readonly List<(CompositionRoundedRectangleGeometry Geometry, CompositionSpriteShape Shape, CompositionColorBrush Brush)> _rimLayers = [];
        private readonly float _radius;
        private const int RimLayers = 6;
        private const float RimReach = 40f;
        private CompositionSpriteShape? _rimFill;
        private CompositionColorBrush? _rimFillBrush;
        private readonly (SpriteVisual Visual, CompositionRadialGradientBrush Brush)? _reflection;
        private readonly (SpriteVisual Visual, CompositionRadialGradientBrush Brush) _sheen;

        private GlassLights(Compositor compositor, float radius, bool reflection)
        {
            _root = compositor.CreateContainerVisual();
            _clipGeometry = compositor.CreateRoundedRectangleGeometry();
            _clipGeometry.CornerRadius = new Vector2(radius);
            _radius = radius;
            if (reflection) _glow = Spot(compositor, clipToComposer: false);
            else
            {
                _rimGlow = compositor.CreateShapeVisual();
                _rimGlow.Clip = compositor.CreateGeometricClip(_clipGeometry);
                _rimFillBrush = compositor.CreateColorBrush();
                _rimFill = compositor.CreateSpriteShape(_clipGeometry);
                _rimFill.FillBrush = _rimFillBrush;
                _rimGlow.Shapes.Add(_rimFill);
                for (var index = 0; index < RimLayers; index++)
                {
                    var geometry = compositor.CreateRoundedRectangleGeometry();
                    var brush = compositor.CreateColorBrush();
                    var shape = compositor.CreateSpriteShape(geometry);
                    shape.StrokeBrush = brush;
                    shape.StrokeThickness = 2 * RimReach * (index + 1) / RimLayers;
                    _rimGlow.Shapes.Add(shape);
                    _rimLayers.Add((geometry, shape, brush));
                }
                _root.Children.InsertAtTop(_rimGlow);
            }
            _reflection = reflection ? Spot(compositor, clipToComposer: true) : null;
            _sheen = Spot(compositor, clipToComposer: true);
        }

        public static GlassLights Create(UIElement host, float radius, bool reflection)
        {
            var compositor = ElementCompositionPreview.GetElementVisual(host).Compositor;
            var lights = new GlassLights(compositor, radius, reflection);
            ElementCompositionPreview.SetElementChildVisual(host, lights._root);
            return lights;
        }

        public void Update(Vector2 offset, Vector2 size, LiquidGlassFrame? frame)
        {
            _root.Offset = new Vector3(offset, 0);
            _root.Size = size;
            _root.IsVisible = frame is not null;
            if (frame is null) return;
            var lights = LiquidGlassAppearance.ComposerLights(frame.Light, Argb(frame.Accent));
            _clipGeometry.Size = size;
            var half = size / 2;
            // Accent glow: light spilling around the glass and, frosted, into it.
            var glow = new Vector2(lights.AccentGlowSpread, lights.AccentGlowRise);
            if (_glow is { } spot)
                Place(spot, -glow, size + glow * 2, half + glow, half + glow, lights.AccentGlowColor, fadeStart: 0.62f);
            if (_rimGlow is not null)
            {
                _rimGlow.Size = size;
                // On request the sidebars glow white, not in the accent color; the strength stays that of the accent glow.
                // Halved again on request (fill and rim strokes alike).
                var white = (((lights.AccentGlowColor >> 24) / 2) << 24) | 0x00FFFFFFu;
                if (_rimFillBrush is not null) _rimFillBrush.Color = Color(white);
                var accent = Color(white);
                var layer = Windows.UI.Color.FromArgb((byte)Math.Clamp(accent.A * 0.25f, 1, 255), accent.R, accent.G, accent.B);
                foreach (var (geometry, _, brush) in _rimLayers)
                {
                    geometry.Size = size;
                    geometry.CornerRadius = new Vector2(_radius);
                    brush.Color = layer;
                }
            }
            // Accent reflection where the accent send button sits (bottom right).
            if (_reflection is { } reflection)
                Place(reflection, Vector2.Zero, size, new Vector2(size.X - 44, size.Y - 26),
                    new Vector2(Math.Min(size.X * 0.45f, 280), Math.Max(size.Y * 0.9f, 60)), lights.AccentReflectionColor, fadeStart: 0f);
            // Sheen: light caught along the top edge of the glass (a tall pane keeps it near the top).
            Place(_sheen, Vector2.Zero, size, new Vector2(size.X * 0.3f, 0),
                new Vector2(size.X * 0.5f, Math.Clamp(size.Y * 0.5f, 36, 90)), lights.SheenColor, fadeStart: 0f);
        }

        private (SpriteVisual Visual, CompositionRadialGradientBrush Brush) Spot(Compositor compositor, bool clipToComposer)
        {
            var brush = compositor.CreateRadialGradientBrush();
            brush.MappingMode = CompositionMappingMode.Absolute;
            var visual = compositor.CreateSpriteVisual();
            visual.Brush = brush;
            if (clipToComposer) visual.Clip = compositor.CreateGeometricClip(_clipGeometry);
            _root.Children.InsertAtTop(visual);
            return (visual, brush);
        }

        private static void Place((SpriteVisual Visual, CompositionRadialGradientBrush Brush) spot, Vector2 offset, Vector2 size,
            Vector2 center, Vector2 radius, uint argb, float fadeStart)
        {
            spot.Visual.Offset = new Vector3(offset, 0);
            spot.Visual.Size = Vector2.Max(size, Vector2.One);
            spot.Brush.EllipseCenter = center;
            spot.Brush.EllipseRadius = Vector2.Max(radius, Vector2.One);
            spot.Brush.ColorStops.Clear();
            var color = Color(argb);
            var compositor = spot.Brush.Compositor;
            spot.Brush.ColorStops.Add(compositor.CreateColorGradientStop(0, color));
            if (fadeStart > 0) spot.Brush.ColorStops.Add(compositor.CreateColorGradientStop(fadeStart, color));
            spot.Brush.ColorStops.Add(compositor.CreateColorGradientStop(1, Windows.UI.Color.FromArgb(0, color.R, color.G, color.B)));
        }

        private static uint Argb(Windows.UI.Color color) =>
            ((uint)color.A << 24) | ((uint)color.R << 16) | ((uint)color.G << 8) | color.B;

        private static Windows.UI.Color Color(uint argb) =>
            Windows.UI.Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
    }
}
