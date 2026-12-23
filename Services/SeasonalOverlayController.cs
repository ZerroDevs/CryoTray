using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace CryoTray.Services
{
    public sealed class SeasonalOverlayController
    {
        private sealed class Particle
        {
            public Ellipse Shape { get; init; } = null!;
            public double X { get; set; }
            public double Y { get; set; }
            public double Vx { get; set; }
            public double Vy { get; set; }
            public double Phase { get; set; }
            public double BaseOpacity { get; set; }
        }

        private sealed class FireworkSpark
        {
            public Ellipse Shape { get; init; } = null!;
            public double X { get; set; }
            public double Y { get; set; }
            public double Vx { get; set; }
            public double Vy { get; set; }
            public double Size { get; set; }
        }

        private sealed class FireworkBurst
        {
            public List<FireworkSpark> Sparks { get; } = new();
            public int Age { get; set; }
            public int MaxAge { get; set; }
        }

        private sealed class TwinkleItem
        {
            public UIElement Element { get; init; } = null!;
            public double Phase { get; init; }
            public double Speed { get; init; }
            public double MinOpacity { get; init; }
            public double MaxOpacity { get; init; }
        }

        private sealed class FloatItem
        {
            public TranslateTransform Transform { get; init; } = null!;
            public double Phase { get; init; }
            public double AmpX { get; init; }
            public double AmpY { get; init; }
            public double Speed { get; init; }
        }

        private const double BannerW = 444.0;
        private const double BannerH = 122.0;

        private readonly Canvas _canvas;
        private readonly FrameworkElement _santaHat;
        private readonly DispatcherTimer _timer;
        private readonly Random _rng = new();
        private readonly List<Particle> _particles = new();
        private readonly List<FireworkBurst> _fireworks = new();
        private readonly List<TwinkleItem> _twinkles = new();
        private readonly List<FloatItem> _floats = new();

        private SeasonalThemeKind _activeKind = SeasonalThemeKind.None;
        private bool _isWindowVisible;
        private bool _isWindowFocused = true;
        private double _lastBuildWidth;
        private double _lastBuildHeight;
        private double _elapsed;
        private double _nextBurstAt = 1.2;

        public SeasonalThemeKind ActiveKind => _activeKind;

        public SeasonalOverlayController(Canvas canvas, FrameworkElement santaHat)
        {
            _canvas = canvas;
            _santaHat = santaHat;
            _timer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(40)
            };
            _timer.Tick += OnTick;
            _canvas.SizeChanged += OnCanvasSizeChanged;
        }

        public void Apply(string? configuredMode, bool isWindowVisible, bool isWindowFocused = true, bool isGameActive = false)
        {
            _isWindowVisible = isWindowVisible;
            _isWindowFocused = isWindowFocused;
            var resolved = SeasonalThemeService.Resolve(configuredMode);
            if (resolved != _activeKind)
            {
                _activeKind = resolved;
                RebuildScene(resolved);
            }

            UpdateAnimationState(isGameActive);
        }

        public void SetWindowState(bool isVisible, bool isFocused, bool isGameActive = false)
        {
            _isWindowVisible = isVisible;
            _isWindowFocused = isFocused;
            UpdateAnimationState(isGameActive);
        }

        public void Stop()
        {
            _timer.Stop();
        }

        public void Detach()
        {
            _timer.Stop();
            _canvas.SizeChanged -= OnCanvasSizeChanged;
        }

        private void OnCanvasSizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (_activeKind == SeasonalThemeKind.None) return;
            double w = e.NewSize.Width;
            double h = e.NewSize.Height;
            if (w < 120 || h < 60) return;
            if (Math.Abs(w - _lastBuildWidth) < 2.0 && Math.Abs(h - _lastBuildHeight) < 2.0) return;
            RebuildScene(_activeKind);
        }

        private void UpdateAnimationState(bool isGameActive)
        {
            bool shouldAnimate =
                _activeKind != SeasonalThemeKind.None &&
                _isWindowVisible &&
                _isWindowFocused &&
                !isGameActive;

            if (shouldAnimate)
            {
                if (!_timer.IsEnabled) _timer.Start();
            }
            else
            {
                _timer.Stop();
            }
        }

        private void RebuildScene(SeasonalThemeKind kind)
        {
            _canvas.Children.Clear();
            _particles.Clear();
            _fireworks.Clear();
            _twinkles.Clear();
            _floats.Clear();
            _elapsed = 0;
            _nextBurstAt = 1.2;

            _santaHat.Visibility = kind == SeasonalThemeKind.Christmas
                ? Visibility.Visible
                : Visibility.Collapsed;

            _canvas.Visibility = kind == SeasonalThemeKind.None
                ? Visibility.Collapsed
                : Visibility.Visible;

            if (kind == SeasonalThemeKind.None) return;

            double w = _canvas.ActualWidth > 120 ? _canvas.ActualWidth : BannerW;
            double h = _canvas.ActualHeight > 60 ? _canvas.ActualHeight : BannerH;
            _lastBuildWidth = w;
            _lastBuildHeight = h;

            switch (kind)
            {
                case SeasonalThemeKind.Christmas:
                    BuildChristmas(w, h);
                    break;
                case SeasonalThemeKind.NewYear:
                    BuildNewYear(w, h);
                    break;
                case SeasonalThemeKind.Halloween:
                    BuildHalloween(w, h);
                    break;
            }
        }

        private void BuildChristmas(double w, double h)
        {
            // Garland wire
            var wire = new Path
            {
                Stroke = FrozenBrush(Color.FromArgb(0x48, 0xFF, 0xFF, 0xFF)),
                StrokeThickness = 1.3,
                Data = Geometry.Parse($"M 0,4 Q {w * 0.25},18 {w * 0.5},6 Q {w * 0.75},18 {w},4")
            };
            _canvas.Children.Add(wire);

            Color[] bulbColors =
            {
                Color.FromRgb(0xFF, 0x6B, 0x77),
                Color.FromRgb(0xFF, 0xE0, 0x7D),
                Color.FromRgb(0x7C, 0xE8, 0xA8),
                Color.FromRgb(0xB8, 0xEC, 0xFF)
            };

            const int bulbCount = 11;
            for (int i = 0; i < bulbCount; i++)
            {
                double t = (i + 0.5) / bulbCount;
                double x = 12 + t * (w - 24);
                double y = 6 + Math.Abs(Math.Sin(t * Math.PI * 2)) * 8;
                Color col = bulbColors[i % bulbColors.Length];

                var halo = new Ellipse
                {
                    Width = 14,
                    Height = 14,
                    Fill = new RadialGradientBrush(
                        Color.FromArgb(0x55, col.R, col.G, col.B),
                        Color.FromArgb(0x00, col.R, col.G, col.B))
                };
                Canvas.SetLeft(halo, x - 7);
                Canvas.SetTop(halo, y - 7);
                _canvas.Children.Add(halo);

                var bulb = new Ellipse
                {
                    Width = 5.6,
                    Height = 5.6,
                    Fill = FrozenBrush(col)
                };
                Canvas.SetLeft(bulb, x - 2.8);
                Canvas.SetTop(bulb, y - 2.8);
                _canvas.Children.Add(bulb);

                _twinkles.Add(new TwinkleItem { Element = halo, Phase = i * 0.7, Speed = 2.0, MinOpacity = 0.25, MaxOpacity = 1.0 });
                _twinkles.Add(new TwinkleItem { Element = bulb, Phase = i * 0.7, Speed = 2.0, MinOpacity = 0.45, MaxOpacity = 1.0 });
            }

            // Soft snowbank along bottom edge
            var snowbank = new Path
            {
                Fill = FrozenBrush(Color.FromArgb(0xC8, 0xF0, 0xF8, 0xFF)),
                Data = Geometry.Parse($"M 0,{h - 6} Q {w * 0.16},{h - 15} {w * 0.32},{h - 8} Q {w * 0.50},{h - 17} {w * 0.68},{h - 9} Q {w * 0.84},{h - 15} {w},{h - 8} L {w},{h + 2} L 0,{h + 2} Z")
            };
            _canvas.Children.Add(snowbank);

            // Slow, gentle drifting snowflakes
            for (int i = 0; i < 24; i++)
            {
                double r = 1.1 + _rng.NextDouble() * 2.0;
                double baseOp = 0.42 + _rng.NextDouble() * 0.38;
                var flake = new Ellipse
                {
                    Width = r * 2,
                    Height = r * 2,
                    Fill = FrozenBrush(Color.FromRgb(0xF0, 0xF8, 0xFF)),
                    Opacity = baseOp
                };
                double x = _rng.NextDouble() * w;
                double y = _rng.NextDouble() * h;
                Canvas.SetLeft(flake, x);
                Canvas.SetTop(flake, y);
                _canvas.Children.Add(flake);

                _particles.Add(new Particle
                {
                    Shape = flake,
                    X = x,
                    Y = y,
                    Vx = (_rng.NextDouble() - 0.5) * 0.11,
                    Vy = 0.10 + _rng.NextDouble() * 0.15,
                    Phase = _rng.NextDouble() * Math.PI * 2,
                    BaseOpacity = baseOp
                });
            }
        }

        private void BuildNewYear(double w, double h)
        {
            // Calm star ribbon near top
            var wire = new Path
            {
                Stroke = FrozenBrush(Color.FromArgb(0x36, 0xFF, 0xE4, 0x96)),
                StrokeThickness = 1.0,
                Data = Geometry.Parse($"M 0,10 Q {w * 0.25},22 {w * 0.5},10 Q {w * 0.75},22 {w},10")
            };
            _canvas.Children.Add(wire);

            double[] xs = { 0.08, 0.18, 0.29, 0.40, 0.50, 0.61, 0.72, 0.83, 0.92 };
            for (int i = 0; i < xs.Length; i++)
            {
                double x = xs[i] * w;
                double y = 11 + Math.Abs(Math.Sin(xs[i] * Math.PI * 2)) * 7;
                double r = (i % 2 == 0) ? 4.2 : 3.2;
                var star = CreateFourPointStar(x, y, r, Color.FromRgb(0xFF, 0xE6, 0x99));
                _canvas.Children.Add(star);
                _twinkles.Add(new TwinkleItem { Element = star, Phase = i * 0.8, Speed = 1.8, MinOpacity = 0.25, MaxOpacity = 0.95 });
            }

            // Extra subtle twinkling sky stars
            (double rx, double ry, double rr)[] skyStars =
            {
                (0.43, 0.36, 2.0), (0.58, 0.28, 2.4), (0.67, 0.52, 1.9),
                (0.36, 0.58, 1.8), (0.74, 0.38, 2.1), (0.51, 0.68, 2.2)
            };
            for (int i = 0; i < skyStars.Length; i++)
            {
                var (rx, ry, rr) = skyStars[i];
                var dot = new Ellipse
                {
                    Width = rr * 2,
                    Height = rr * 2,
                    Fill = FrozenBrush(Color.FromArgb(0xBF, 0xFF, 0xF4, 0xD2))
                };
                Canvas.SetLeft(dot, rx * w - rr);
                Canvas.SetTop(dot, ry * h - rr);
                _canvas.Children.Add(dot);
                _twinkles.Add(new TwinkleItem { Element = dot, Phase = i * 1.1 + 0.3, Speed = 1.5, MinOpacity = 0.20, MaxOpacity = 0.85 });
            }

            // Gentle drifting golden sparkles
            for (int i = 0; i < 12; i++)
            {
                double r = 1.0 + _rng.NextDouble() * 1.2;
                double baseOp = 0.25 + _rng.NextDouble() * 0.45;
                var sp = new Ellipse
                {
                    Width = r * 2,
                    Height = r * 2,
                    Fill = FrozenBrush(Color.FromRgb(0xFF, 0xE6, 0x99)),
                    Opacity = baseOp
                };
                double x = _rng.NextDouble() * w;
                double y = _rng.NextDouble() * h;
                Canvas.SetLeft(sp, x);
                Canvas.SetTop(sp, y);
                _canvas.Children.Add(sp);
                _particles.Add(new Particle
                {
                    Shape = sp,
                    X = x,
                    Y = y,
                    Vx = (_rng.NextDouble() - 0.5) * 0.08,
                    Vy = 0.04 + _rng.NextDouble() * 0.06,
                    Phase = _rng.NextDouble() * Math.PI * 2,
                    BaseOpacity = baseOp
                });
            }

            // Seed one soft burst immediately so preview snapshots show fireworks right away
            SpawnFireworkBurst(w, h);
        }

        private void BuildHalloween(double w, double h)
        {
            // Soft full moon in open upper-center sky
            double mx = w * 0.55;
            double my = h * 0.34;
            var halo = new Ellipse
            {
                Width = 78,
                Height = 78,
                Fill = new RadialGradientBrush(
                    Color.FromArgb(0x28, 0xFF, 0xF4, 0xD6),
                    Color.FromArgb(0x00, 0xFF, 0xF4, 0xD6))
            };
            Canvas.SetLeft(halo, mx - 39);
            Canvas.SetTop(halo, my - 39);
            _canvas.Children.Add(halo);

            var moon = new Ellipse
            {
                Width = 40,
                Height = 40,
                Fill = FrozenBrush(Color.FromArgb(0xDD, 0xFF, 0xF6, 0xDC))
            };
            Canvas.SetLeft(moon, mx - 20);
            Canvas.SetTop(moon, my - 20);
            _canvas.Children.Add(moon);

            // Real curved spiderwebs in TOP-LEFT and TOP-RIGHT corners (soft opacity, clear center)
            var webBrush = FrozenBrush(Color.FromArgb(0x3D, 0xFF, 0xFF, 0xFF));
            AddLine(0, 0, 66, 52, webBrush, 0.9);
            AddLine(0, 0, 88, 28, webBrush, 0.9);
            AddLine(0, 0, 96, 8, webBrush, 0.9);
            AddLine(0, 0, 28, 60, webBrush, 0.9);
            _canvas.Children.Add(new Path { Stroke = webBrush, StrokeThickness = 0.8, Data = Geometry.Parse("M 10,21 Q 16,17 22,17 Q 26,11 28,8 Q 30,4 32,2") });
            _canvas.Children.Add(new Path { Stroke = webBrush, StrokeThickness = 0.8, Data = Geometry.Parse("M 19,38 Q 31,30 42,30 Q 50,20 55,14 Q 59,7 61,4") });
            _canvas.Children.Add(new Path { Stroke = webBrush, StrokeThickness = 0.8, Data = Geometry.Parse("M 27,54 Q 44,42 62,46 Q 74,31 82,24 Q 88,14 92,8") });

            var webBrushR = FrozenBrush(Color.FromArgb(0x32, 0xFF, 0xFF, 0xFF));
            AddLine(w, 0, w - 66, 54, webBrushR, 0.85);
            AddLine(w, 0, w - 88, 32, webBrushR, 0.85);
            AddLine(w, 0, w - 96, 10, webBrushR, 0.85);
            _canvas.Children.Add(new Path { Stroke = webBrushR, StrokeThickness = 0.8, Data = Geometry.Parse($"M {w - 14},15 Q {w - 20},11 {w - 26},11 Q {w - 29},6 {w - 31},3") });
            _canvas.Children.Add(new Path { Stroke = webBrushR, StrokeThickness = 0.8, Data = Geometry.Parse($"M {w - 30},32 Q {w - 43},23 {w - 54},20 Q {w - 60},11 {w - 64},5") });
            _canvas.Children.Add(new Path { Stroke = webBrushR, StrokeThickness = 0.8, Data = Geometry.Parse($"M {w - 46},48 Q {w - 65},35 {w - 82},29 Q {w - 89},17 {w - 93},8") });

            // Bats drifting calmly across the moon / open sky
            AddBat(mx - 4, my - 2, 0.85, 0xB8, 0.0);
            AddBat(mx + 36, my - 12, 0.54, 0x90, 2.2);
            AddBat(mx - 46, my + 12, 0.44, 0x7A, 4.1);

            // Misty low hill silhouette along bottom
            var hill = new Path
            {
                Fill = FrozenBrush(Color.FromArgb(0x75, 0x0C, 0x08, 0x0E)),
                Data = Geometry.Parse($"M 0,{h - 8} Q {w * 0.16},{h - 20} {w * 0.33},{h - 12} Q {w * 0.50},{h - 28} {w * 0.67},{h - 14} Q {w * 0.84},{h - 24} {w},{h - 10} L {w},{h + 2} L 0,{h + 2} Z")
            };
            _canvas.Children.Add(hill);

            // Glowing Jack-o'-lantern pair tucked neatly in open bottom-center
            var p1 = BuildPumpkin(w * 0.52, h - 18, 0.82);
            _canvas.Children.Add(p1);
            _twinkles.Add(new TwinkleItem { Element = p1, Phase = 0, Speed = 1.6, MinOpacity = 0.84, MaxOpacity = 1.0 });

            var p2 = BuildPumpkin(w * 0.59, h - 12, 0.50);
            _canvas.Children.Add(p2);
            _twinkles.Add(new TwinkleItem { Element = p2, Phase = 1.4, Speed = 1.6, MinOpacity = 0.82, MaxOpacity = 1.0 });

            // Sparse slow ambient fireflies
            for (int i = 0; i < 9; i++)
            {
                double r = 1.1 + _rng.NextDouble() * 1.1;
                double baseOp = 0.20 + _rng.NextDouble() * 0.40;
                var ff = new Ellipse
                {
                    Width = r * 2,
                    Height = r * 2,
                    Fill = FrozenBrush(Color.FromRgb(0xFF, 0xB4, 0x5F)),
                    Opacity = baseOp
                };
                double x = _rng.NextDouble() * w;
                double y = _rng.NextDouble() * h;
                Canvas.SetLeft(ff, x);
                Canvas.SetTop(ff, y);
                _canvas.Children.Add(ff);
                _particles.Add(new Particle
                {
                    Shape = ff,
                    X = x,
                    Y = y,
                    Vx = (_rng.NextDouble() - 0.5) * 0.08,
                    Vy = -(0.04 + _rng.NextDouble() * 0.06),
                    Phase = _rng.NextDouble() * Math.PI * 2,
                    BaseOpacity = baseOp
                });
            }
        }

        private void AddBat(double cx, double cy, double s, byte alpha, double phase)
        {
            var bat = new Path
            {
                Fill = FrozenBrush(Color.FromArgb(alpha, 0x0C, 0x08, 0x0E)),
                Data = Geometry.Parse(
                    $"M {cx},{cy - 3 * s} " +
                    $"Q {cx - 4 * s},{cy - 10 * s} {cx - 12 * s},{cy - 6 * s} " +
                    $"Q {cx - 18 * s},{cy - 11 * s} {cx - 24 * s},{cy - 2 * s} " +
                    $"Q {cx - 16 * s},{cy + 1 * s} {cx - 12 * s},{cy + 6 * s} " +
                    $"Q {cx - 8 * s},{cy + 1 * s} {cx - 4 * s},{cy + 5 * s} " +
                    $"L {cx},{cy + 7 * s} " +
                    $"L {cx + 4 * s},{cy + 5 * s} " +
                    $"Q {cx + 8 * s},{cy + 1 * s} {cx + 12 * s},{cy + 6 * s} " +
                    $"Q {cx + 16 * s},{cy + 1 * s} {cx + 24 * s},{cy - 2 * s} " +
                    $"Q {cx + 18 * s},{cy - 11 * s} {cx + 12 * s},{cy - 6 * s} " +
                    $"Q {cx + 4 * s},{cy - 10 * s} {cx},{cy - 3 * s} Z")
            };
            var tt = new TranslateTransform();
            bat.RenderTransform = tt;
            _canvas.Children.Add(bat);
            _floats.Add(new FloatItem { Transform = tt, Phase = phase, AmpX = 6, AmpY = 3, Speed = 0.85 });
        }

        private static Canvas BuildPumpkin(double cx, double cy, double s)
        {
            var g = new Canvas();
            var glow = new Ellipse
            {
                Width = 54 * s,
                Height = 42 * s,
                Fill = new RadialGradientBrush(
                    Color.FromArgb(0x4E, 0xFF, 0x8C, 0x1A),
                    Color.FromArgb(0x00, 0xFF, 0x55, 0x00))
            };
            Canvas.SetLeft(glow, -27 * s);
            Canvas.SetTop(glow, -21 * s);
            g.Children.Add(glow);

            g.Children.Add(new Path
            {
                Fill = FrozenBrush(Color.FromRgb(0x3E, 0x5E, 0x26)),
                Data = Geometry.Parse($"M {-3 * s},{-16 * s} Q {-1 * s},{-25 * s} {5 * s},{-23 * s} L {3 * s},{-15 * s} Z")
            });

            var dark = FrozenBrush(Color.FromRgb(0xC9, 0x4F, 0x08));
            var mid = FrozenBrush(Color.FromRgb(0xF9, 0x73, 0x16));
            var bright = FrozenBrush(Color.FromRgb(0xFF, 0x94, 0x2E));
            foreach (var (dx, rw, rh, br) in new[] { (-13.0, 22.0, 30.0, dark), (13.0, 22.0, 30.0, dark), (-6.0, 22.0, 32.0, mid), (6.0, 22.0, 32.0, mid), (0.0, 20.0, 34.0, bright) })
            {
                var lobe = new Ellipse { Width = rw * s, Height = rh * s, Fill = br };
                Canvas.SetLeft(lobe, dx * s - rw * s / 2);
                Canvas.SetTop(lobe, -rh * s / 2);
                g.Children.Add(lobe);
            }

            var face = FrozenBrush(Color.FromRgb(0xFF, 0xF0, 0x99));
            g.Children.Add(new Path { Fill = face, Data = Geometry.Parse($"M {-10 * s},{-2 * s} L {-5 * s},{-8 * s} L {-1 * s},{-2 * s} Z") });
            g.Children.Add(new Path { Fill = face, Data = Geometry.Parse($"M {1 * s},{-2 * s} L {5 * s},{-8 * s} L {10 * s},{-2 * s} Z") });
            g.Children.Add(new Path { Fill = face, Data = Geometry.Parse($"M {-11 * s},{4 * s} Q 0,{12 * s} {11 * s},{4 * s} L {6 * s},{6 * s} L {3 * s},{3 * s} L 0,{7 * s} L {-3 * s},{3 * s} L {-6 * s},{6 * s} Z") });

            Canvas.SetLeft(g, cx);
            Canvas.SetTop(g, cy);
            return g;
        }

        private static Path CreateFourPointStar(double cx, double cy, double r, Color col)
        {
            double inner = r * 0.28;
            var star = new Path
            {
                Fill = FrozenBrush(col),
                Data = Geometry.Parse(
                    $"M {cx},{cy - r} L {cx + inner},{cy - inner} L {cx + r},{cy} " +
                    $"L {cx + inner},{cy + inner} L {cx},{cy + r} L {cx - inner},{cy + inner} " +
                    $"L {cx - r},{cy} L {cx - inner},{cy - inner} Z")
            };
            return star;
        }

        private void AddLine(double x1, double y1, double x2, double y2, Brush brush, double thickness)
        {
            _canvas.Children.Add(new Line { X1 = x1, Y1 = y1, X2 = x2, Y2 = y2, Stroke = brush, StrokeThickness = thickness });
        }

        private void SpawnFireworkBurst(double w, double h)
        {
            double cx = w * 0.34 + _rng.NextDouble() * (w * 0.34);
            double cy = h * 0.24 + _rng.NextDouble() * (h * 0.42);
            Color[][] palettes =
            {
                new[] { Color.FromRgb(0xFF, 0xE5, 0x99), Color.FromRgb(0xFF, 0xD1, 0x66) },
                new[] { Color.FromRgb(0xFF, 0xF1, 0xC2), Color.FromRgb(0xA8, 0xE6, 0xFF) },
                new[] { Color.FromRgb(0xFF, 0xD8, 0xB8), Color.FromRgb(0xFF, 0xE6, 0x99) }
            };
            var pal = palettes[_rng.Next(palettes.Length)];
            var burst = new FireworkBurst { MaxAge = 88, Age = 18 };
            const int count = 14;
            for (int i = 0; i < count; i++)
            {
                double ang = (i / (double)count) * Math.PI * 2 + (_rng.NextDouble() - 0.5) * 0.16;
                double spd = 0.45 + _rng.NextDouble() * 0.42;
                double size = 2.6 + _rng.NextDouble() * 1.6;
                var sp = new Ellipse { Width = size, Height = size, Fill = FrozenBrush(pal[i % pal.Length]), Opacity = 0.72 };
                Canvas.SetLeft(sp, cx + Math.Cos(ang) * spd * 14);
                Canvas.SetTop(sp, cy + Math.Sin(ang) * spd * 14);
                _canvas.Children.Add(sp);
                burst.Sparks.Add(new FireworkSpark
                {
                    Shape = sp,
                    X = cx + Math.Cos(ang) * spd * 14,
                    Y = cy + Math.Sin(ang) * spd * 14,
                    Vx = Math.Cos(ang) * spd,
                    Vy = Math.Sin(ang) * spd,
                    Size = size
                });
            }
            _fireworks.Add(burst);
        }

        private void OnTick(object? sender, EventArgs e)
        {
            if (_activeKind == SeasonalThemeKind.None) return;

            _elapsed += 0.04;
            double w = _canvas.ActualWidth > 120 ? _canvas.ActualWidth : BannerW;
            double h = _canvas.ActualHeight > 60 ? _canvas.ActualHeight : BannerH;
            _lastBuildWidth = w;
            _lastBuildHeight = h;

            foreach (var p in _particles)
            {
                p.X += p.Vx + Math.Sin(_elapsed * 0.9 + p.Phase) * 0.09;
                p.Y += p.Vy;
                if (p.Y > h + 4) { p.Y = -4; p.X = _rng.NextDouble() * w; }
                if (p.Y < -4) { p.Y = h + 4; p.X = _rng.NextDouble() * w; }
                if (p.X > w + 4) p.X = -4;
                if (p.X < -4) p.X = w + 4;
                Canvas.SetLeft(p.Shape, p.X);
                Canvas.SetTop(p.Shape, p.Y);
                double pulse = 0.70 + 0.30 * Math.Sin(_elapsed * 1.8 + p.Phase);
                p.Shape.Opacity = p.BaseOpacity * pulse;
            }

            foreach (var tw in _twinkles)
            {
                double wave = 0.5 + 0.5 * Math.Sin(_elapsed * tw.Speed + tw.Phase);
                tw.Element.Opacity = tw.MinOpacity + wave * (tw.MaxOpacity - tw.MinOpacity);
            }

            foreach (var fl in _floats)
            {
                fl.Transform.X = Math.Sin(_elapsed * fl.Speed + fl.Phase) * fl.AmpX;
                fl.Transform.Y = Math.Cos(_elapsed * fl.Speed * 1.3 + fl.Phase) * fl.AmpY;
            }

            if (_activeKind == SeasonalThemeKind.NewYear)
            {
                if (_elapsed >= _nextBurstAt && _fireworks.Count < 2)
                {
                    SpawnFireworkBurst(w, h);
                    _nextBurstAt = _elapsed + 2.6 + _rng.NextDouble() * 1.4;
                }

                for (int i = _fireworks.Count - 1; i >= 0; i--)
                {
                    var fw = _fireworks[i];
                    fw.Age++;
                    double prog = fw.Age / (double)fw.MaxAge;
                    double alpha = prog < 0.2 ? (prog / 0.2) * 0.75 : Math.Max(0, (1 - (prog - 0.2) / 0.8) * 0.75);
                    foreach (var s in fw.Sparks)
                    {
                        s.X += s.Vx;
                        s.Y += s.Vy;
                        s.Vx *= 0.965;
                        s.Vy = s.Vy * 0.965 + 0.008;
                        s.Shape.Opacity = alpha;
                        Canvas.SetLeft(s.Shape, s.X);
                        Canvas.SetTop(s.Shape, s.Y);
                    }
                    if (fw.Age >= fw.MaxAge)
                    {
                        foreach (var s in fw.Sparks) _canvas.Children.Remove(s.Shape);
                        _fireworks.RemoveAt(i);
                    }
                }
            }
        }

        private static SolidColorBrush FrozenBrush(Color color)
        {
            var b = new SolidColorBrush(color);
            b.Freeze();
            return b;
        }
    }
}
