using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using System.Windows.Controls;
using System.Windows.Shapes;

namespace ProjectProgress;

internal static class MotionPolicy
{
    internal static bool Allows(bool clientAreaAnimation, bool highContrast) => clientAreaAnimation && !highContrast;
#if QA_RENDER
    internal static bool? TestEnabled { get; set; }
#endif
    internal static bool Enabled
    {
        get
        {
#if QA_RENDER
            if (TestEnabled is bool value) return value;
#endif
            return Allows(SystemParameters.ClientAreaAnimation, SystemParameters.HighContrast);
        }
    }
}

public partial class Desk
{
    private const int FoldPanels = 4;
    private const double FoldMs = 440, LayoutMs = 460;
    private readonly Dictionary<int, FrameworkElement> layoutItems = new();
    private readonly List<(TranslateTransform Move, Point End)> flights = new();
    private readonly List<AxisAngleRotation3D> foldAngles = new();
    private readonly List<(Animatable Target, DependencyProperty Property, AnimationClock Clock)> layoutClocks = new();
    private int layoutGeneration;
    private readonly List<(Animatable Target, DependencyProperty Property, AnimationClock Clock)> foldClocks = new();
    private int foldGeneration;

    private bool MotionActive => foldClocks.Count > 0 || layoutClocks.Count > 0;
    private void AttachMotion() => SystemParameters.StaticPropertyChanged += SystemMotionChanged;
    private void DetachMotion()
    {
        SystemParameters.StaticPropertyChanged -= SystemMotionChanged;
        StopThemeMotion(); StopLayoutMotion();
    }

    private void SystemMotionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (null or "" or nameof(SystemParameters.HighContrast) or nameof(SystemParameters.ClientAreaAnimation))) return;
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => SystemMotionChanged(sender, e)));
            return;
        }
        StopThemeMotion(); StopLayoutMotion();
        Themes.Apply(viewSettings.Theme);
        RefreshMotionContent();
    }

    private void RefreshMotionContent()
    {
        if (snapshot is null || snapshot.Milestones.Length == 0) return;
        DrawTrack(snapshot.Milestones.Count(m => m.Verified), snapshot.Milestones.Length);
        RenderRows();
    }

    private void AnimateTheme(int theme)
    {
        StopThemeMotion(); StopLayoutMotion();
        var previous = MotionPolicy.Enabled ? CaptureStage() : null;
        Themes.Apply(theme);
        if (previous is null) return;
        double w = ThemeStage.ActualWidth, h = ThemeStage.ActualHeight;
        double d = w / FoldPanels;
        double cameraZ = w / (2 * Math.Tan(40 * Math.PI / 360));
        FoldView.Camera = new PerspectiveCamera(new Point3D(0, 0, cameraZ), new Vector3D(0, 0, -1),
            new Vector3D(0, 1, 0), 40) { NearPlaneDistance = 0.1, FarPlaneDistance = cameraZ * 5 };
        var lights = new Model3DGroup();
        lights.Children.Add(new AmbientLight(Color.FromRgb(190, 190, 190)));
        lights.Children.Add(new DirectionalLight(Color.FromRgb(75, 75, 75), new Vector3D(.65, -.2, -1)));
        FoldView.Children.Add(new ModelVisual3D { Content = lights });
        int generation = foldGeneration;
        for (int i = 0; i < FoldPanels; i++)
        {
            double u0 = i / (double)FoldPanels, u1 = (i + 1) / (double)FoldPanels;
            var mesh = new MeshGeometry3D
            {
                Positions = new Point3DCollection { new(0, h / 2, 0), new(0, -h / 2, 0), new(d, -h / 2, 0), new(d, h / 2, 0) },
                TextureCoordinates = new PointCollection { new(0, 0), new(0, 1), new(1, 1), new(1, 0) },
                TriangleIndices = new Int32Collection { 0, 1, 2, 0, 2, 3 }
            };
            var angle = new AxisAngleRotation3D(new Vector3D(0, 1, 0), 0);
            var shift = new TranslateTransform3D(-w / 2 + i * d, 0, 0);
            var transform = new Transform3DGroup();
            transform.Children.Add(new RotateTransform3D(angle)); transform.Children.Add(shift);
            int left = (int)Math.Round(previous.PixelWidth * u0);
            int right = (int)Math.Round(previous.PixelWidth * u1);
            var tile = new CroppedBitmap(previous, new Int32Rect(left, 0, right - left, previous.PixelHeight));
            var brush = new ImageBrush(tile) { Stretch = Stretch.Fill };
            foldAngles.Add(angle);
            var rotation = new DoubleAnimation(0, i % 2 == 0 ? -90 : 90, new Duration(TimeSpan.FromMilliseconds(FoldMs)))
            { EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } };
            var clock = ApplyFoldClock(angle, AxisAngleRotation3D.AngleProperty, rotation);
            if (i == 0) clock.Completed += (_, _) => { if (generation == foldGeneration) StopThemeMotion(); };
            int hinge = i;
            ApplyFoldClock(shift, TranslateTransform3D.OffsetXProperty,
                FoldPosition(t => (-w / 2 + hinge * d) * Math.Cos(FoldRadians(t))));
            ApplyFoldClock(shift, TranslateTransform3D.OffsetZProperty,
                FoldPosition(t => (hinge % 2) * d * Math.Sin(FoldRadians(t))));
            var model = new GeometryModel3D(mesh, new DiffuseMaterial(brush)) { Transform = transform };
            FoldView.Children.Add(new ModelVisual3D { Content = model });
        }
        FoldView.Visibility = Visibility.Visible;
    }

    private static double FoldRadians(double t) => Math.PI / 4 * (1 - Math.Cos(Math.PI * t));

    private AnimationClock ApplyFoldClock(Animatable target, DependencyProperty property, DoubleAnimationBase animation)
    {
        var clock = (AnimationClock)animation.CreateClock(true);
        target.ApplyAnimationClock(property, clock);
        foldClocks.Add((target, property, clock));
        clock.Controller?.Begin();
        return clock;
    }

    private static DoubleAnimationUsingKeyFrames FoldPosition(Func<double, double> value)
    {
        var a = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(FoldMs) };
        for (int k = 0; k <= 16; k++)
            a.KeyFrames.Add(new LinearDoubleKeyFrame(value(k / 16.0), KeyTime.FromPercent(k / 16.0)));
        return a;
    }
    private RenderTargetBitmap? CaptureStage()
    {
        if (!ThemeStage.IsMeasureValid || !ThemeStage.IsArrangeValid) (Content as FrameworkElement)?.UpdateLayout();
        double w = ThemeStage.ActualWidth, h = ThemeStage.ActualHeight;
        if (!ThemeStage.IsMeasureValid || !ThemeStage.IsArrangeValid || w < 1 || h < 1) return null;
        var dpi = VisualTreeHelper.GetDpi(ThemeStage);
        int pw = (int)Math.Ceiling(w * dpi.DpiScaleX), ph = (int)Math.Ceiling(h * dpi.DpiScaleY);
        if (pw < FoldPanels || ph < 1 || (long)pw * ph > 4_000_000) return null;
        var bitmap = new RenderTargetBitmap(pw, ph, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        var drawing = new DrawingVisual();
        using (var dc = drawing.RenderOpen())
        {
            var area = new Rect(0, 0, w, h);
            var offset = VisualTreeHelper.GetOffset(ThemeStage);
            var brush = new VisualBrush(ThemeStage)
            {
                Stretch = Stretch.Fill, ViewboxUnits = BrushMappingMode.Absolute, Viewbox = new Rect(offset.X, offset.Y, w, h),
                ViewportUnits = BrushMappingMode.Absolute, Viewport = area
            };
            dc.DrawRectangle(brush, null, area);
        }
        bitmap.Render(drawing); bitmap.Freeze();
        return bitmap;
    }

    private T RegisterLayoutItem<T>(int index, T element) where T : FrameworkElement
    {
        layoutItems[index] = element;
        return element;
    }

    private Dictionary<int, Rect> CaptureLayoutPositions()
    {
        var result = new Dictionary<int, Rect>();
        if (!MotionPolicy.Enabled) return result;
        if (!ThemeStage.IsMeasureValid || !ThemeStage.IsArrangeValid) (Content as FrameworkElement)?.UpdateLayout();
        var viewport = new Rect(0, 0, ThemeStage.ActualWidth, ThemeStage.ActualHeight);
        foreach (var (index, element) in layoutItems)
        {
            if (!element.IsArrangeValid || element.ActualWidth < 1 || element.ActualHeight < 1) continue;
            try
            {
                var rect = element.TransformToAncestor(ThemeStage).TransformBounds(new Rect(element.RenderSize));
                if (rect.IntersectsWith(viewport)) result[index] = rect;
            }
            catch (InvalidOperationException) { }
        }
        return result;
    }

    private void AnimateLayout(Dictionary<int, Rect> previous)
    {
        StopLayoutMotion();
        if (!MotionPolicy.Enabled || previous.Count == 0) return;
        (Content as FrameworkElement)?.UpdateLayout();
        var current = CaptureLayoutPositions();
        int generation = layoutGeneration;
        foreach (var (index, old) in previous.OrderBy(p => p.Key))
        {
            if (flights.Count >= 18 || !current.TryGetValue(index, out var next)) continue;
            var from = new Point(old.X + 12, old.Y + Math.Min(18, old.Height / 2));
            var to = new Point(next.X + 12, next.Y + Math.Min(18, next.Height / 2));
            double dx = to.X - from.X, dy = to.Y - from.Y, distance = Math.Sqrt(dx * dx + dy * dy);
            if (distance < 12) continue;
            double arc = Math.Min(index == selected ? 68 : 42, distance * .24);
            double bx = -dy / distance * arc, by = dx / distance * arc;
            if (by > 0) { bx = -bx; by = -by; }
            bool active = index == selected;
            if (active) DrawFlightRoute(from, to, bx, by);
            var token = new Grid { Width = active ? 17 : 10, Height = active ? 17 : 10 };
            var rim = new Ellipse
            {
                Fill = BrushFor("CanvasBrush"), Stroke = BrushFor(active ? "PrimaryBrush" : "SecondaryBrush"),
                StrokeThickness = active ? 2 : 1.5
            };
            token.Children.Add(rim);
            if (active) token.Children.Add(new Ellipse { Width = 5, Height = 5, Fill = BrushFor("PrimaryBrush") });
            var move = new TranslateTransform();
            token.RenderTransform = move;
            Canvas.SetLeft(token, -token.Width / 2); Canvas.SetTop(token, -token.Height / 2);
            FlightLayer.Children.Add(token);
            flights.Add((move, to));
            var clock = ApplyLayoutClock(move, TranslateTransform.XProperty, FlightPosition(from.X, to.X, bx, 0));
            if (flights.Count == 1) clock.Completed += (_, _) => { if (generation == layoutGeneration) StopLayoutMotion(); };
            ApplyLayoutClock(move, TranslateTransform.YProperty, FlightPosition(from.Y, to.Y, by, 0));
            foreach (var (size, delay, opacity) in active
                ? new[] { (6.0, .055, .8), (4.0, .11, .55), (2.5, .17, .35) }
                : new[] { (4.0, .09, .55) })
            {
                var tail = new Ellipse { Width = size, Height = size, Fill = BrushFor("SecondaryBrush"), Opacity = opacity };
                var tailMove = new TranslateTransform();
                tail.RenderTransform = tailMove;
                Canvas.SetLeft(tail, -size / 2); Canvas.SetTop(tail, -size / 2); FlightLayer.Children.Insert(0, tail);
                ApplyLayoutClock(tailMove, TranslateTransform.XProperty, FlightPosition(from.X, to.X, bx, delay));
                ApplyLayoutClock(tailMove, TranslateTransform.YProperty, FlightPosition(from.Y, to.Y, by, delay));
            }        }
        if (flights.Count > 0) FlightLayer.Visibility = Visibility.Visible;
    }

    private void DrawFlightRoute(Point from, Point to, double bx, double by)
    {
        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            context.BeginFigure(from, false, false);
            for (int i = 1; i <= 24; i++)
            {
                double t = i / 24.0, bend = Math.Sin(Math.PI * t);
                context.LineTo(new Point(from.X + (to.X - from.X) * t + bx * bend,
                    from.Y + (to.Y - from.Y) * t + by * bend), true, false);
            }
        }
        geometry.Freeze();
        FlightLayer.Children.Insert(0, new System.Windows.Shapes.Path
        {
            Data = geometry, Stroke = BrushFor("PrimaryBrush"), StrokeThickness = 1.25, Opacity = .22
        });
    }
    private AnimationClock ApplyLayoutClock(Animatable target, DependencyProperty property, DoubleAnimationBase animation)
    {
        var clock = (AnimationClock)animation.CreateClock(true);
        target.ApplyAnimationClock(property, clock);
        layoutClocks.Add((target, property, clock));
        clock.Controller?.Begin();
        return clock;
    }

    private static DoubleAnimationUsingKeyFrames FlightPosition(double start, double end, double bow, double delay)
    {
        var a = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(LayoutMs) };
        for (int k = 0; k <= 20; k++)
        {
            double t = Math.Clamp((k / 20.0 - delay) / (1 - delay), 0, 1);
            double p = t * t * (3 - 2 * t);
            a.KeyFrames.Add(new LinearDoubleKeyFrame(start + (end - start) * p + bow * Math.Sin(Math.PI * p),
                KeyTime.FromPercent(k / 20.0)));
        }
        return a;
    }
    private void StopThemeMotion()
    {
        foldGeneration++;
        foreach (var (target, property, clock) in foldClocks)
        {
            target.ApplyAnimationClock(property, null);
            clock.Controller?.Remove();
        }
        foldClocks.Clear();
        FoldView.Visibility = Visibility.Collapsed;
        FoldView.Children.Clear(); FoldView.Camera = null; foldAngles.Clear();
    }
    private void StopLayoutMotion()
    {
        layoutGeneration++;
        foreach (var (target, property, clock) in layoutClocks)
        {
            target.ApplyAnimationClock(property, null);
            clock.Controller?.Remove();
        }
        layoutClocks.Clear();
        FlightLayer.Visibility = Visibility.Collapsed; FlightLayer.Children.Clear(); flights.Clear();
    }

#if QA_RENDER
    internal void SeekMotion(double fraction)
    {
        double f = Math.Clamp(fraction, 0, .999);
        foreach (var (_, _, clock) in foldClocks.ToArray()) clock.Controller?.SeekAlignedToLastTick(TimeSpan.FromMilliseconds(FoldMs * f), TimeSeekOrigin.BeginTime);
        foreach (var (_, _, clock) in layoutClocks.ToArray()) clock.Controller?.SeekAlignedToLastTick(TimeSpan.FromMilliseconds(LayoutMs * f), TimeSeekOrigin.BeginTime);
    }
    internal bool HasMotion => MotionActive;
    internal double FoldAngle => foldAngles.Count > 0 ? Math.Abs(foldAngles[0].Angle) : double.NaN;
    internal int SelectedMilestone => selected;
    internal double LayoutDistance => flights.Sum(p => Math.Abs(p.Move.X - p.End.X) + Math.Abs(p.Move.Y - p.End.Y));
    internal void FinishMotion() { StopThemeMotion(); Themes.Apply(viewSettings.Theme); StopLayoutMotion(); RefreshMotionContent(); }
#endif
}