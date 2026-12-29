using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Path = Microsoft.UI.Xaml.Shapes.Path;

namespace MechControl.Controls;

/// <summary>
/// 灯效矢量图标。所有图标都用 24×24 画布自绘，避免用含义不清的字体字形。
/// 容器与线条颜色由调用方按 Monet 角色传入，主题切换时用 SetBrushes 重涂。
/// </summary>
public sealed class EffectIconVisual
{
    private readonly List<Shape> _strokes = new();
    private readonly List<Shape> _fills = new();

    internal EffectIconVisual(Border root)
    {
        Root = root;
    }

    public Border Root { get; }

    internal void AddStroke(Shape shape) => _strokes.Add(shape);

    internal void AddFill(Shape shape) => _fills.Add(shape);

    public void SetBrushes(Brush background, Brush foreground)
    {
        Root.Background = background;
        foreach (Shape shape in _strokes)
        {
            shape.Stroke = foreground;
        }

        foreach (Shape shape in _fills)
        {
            shape.Fill = foreground;
        }
    }
}

public static class EffectIconFactory
{
    public static EffectIconVisual Create(string key, Brush background, Brush foreground)
    {
        var canvas = new Canvas { Width = 24, Height = 24 };
        var root = new Border
        {
            Width = 40,
            Height = 40,
            CornerRadius = new CornerRadius(12),
            Background = background,
            Child = new Viewbox
            {
                Width = 22,
                Height = 22,
                Stretch = Stretch.Uniform,
                Child = canvas
            }
        };

        var visual = new EffectIconVisual(root);
        Build(visual, canvas, key);
        visual.SetBrushes(background, foreground);
        return visual;
    }

    private static void Build(EffectIconVisual visual, Canvas canvas, string key)
    {
        switch (key)
        {
            case "static":
                AddRect(visual, canvas, 5, 5, 14, 14, 4, filled: true);
                break;

            case "breath":
                AddEllipse(visual, canvas, 4, 4, 16, 16);
                AddEllipse(visual, canvas, 7.5, 7.5, 9, 9);
                AddEllipse(visual, canvas, 10.5, 10.5, 3, 3, filled: true);
                break;

            case "rainbow":
                AddArc(visual, canvas, 12, 18, 9, 180, 360);
                AddArc(visual, canvas, 12, 18, 6.4, 180, 360);
                AddArc(visual, canvas, 12, 18, 3.8, 180, 360);
                break;

            case "wave":
                AddPolyline(visual, canvas, 1.8,
                    new Point(2, 12), new Point(6, 8), new Point(10, 16),
                    new Point(14, 8), new Point(18, 16), new Point(22, 12));
                break;

            case "sparkle":
                AddStar(visual, canvas, 12, 12, 9.5, 3.4);
                break;

            case "flame":
                AddFlame(visual, canvas);
                break;

            case "rain":
                AddLine(visual, canvas, 8, 4.5, 6, 10);
                AddLine(visual, canvas, 12, 3.5, 10, 11.5);
                AddLine(visual, canvas, 16, 5, 14, 12);
                AddEllipse(visual, canvas, 10.5, 16.5, 3, 3, filled: true);
                break;

            case "matrix":
                for (int row = 0; row < 3; row++)
                {
                    for (int col = 0; col < 3; col++)
                    {
                        double size = 3.2 - row * 0.6;
                        AddEllipse(visual, canvas,
                            6 + col * 5.2, 6 + row * 5.2, size, size,
                            filled: true, opacity: 1.0 - row * 0.22);
                    }
                }

                break;

            case "ripple":
                AddEllipse(visual, canvas, 2.5, 2.5, 19, 19);
                AddEllipse(visual, canvas, 6, 6, 12, 12);
                AddEllipse(visual, canvas, 10, 10, 4, 4, filled: true);
                break;

            case "quicksand":
                AddPolyline(visual, canvas, 2.4, new Point(3, 5), new Point(19, 17));
                AddPolyline(visual, canvas, 2.4, new Point(2, 12), new Point(15, 22));
                AddPolyline(visual, canvas, 2.4, new Point(8, 2), new Point(22, 13));
                break;

            case "current":
                AddPolyline(visual, canvas, 1.9,
                    new Point(2, 14), new Point(6, 8), new Point(10, 16),
                    new Point(14, 7), new Point(18, 13), new Point(22, 10));
                AddEllipse(visual, canvas, 20, 9.2, 2.2, 2.2, filled: true);
                break;

            case "wheel":
                AddEllipse(visual, canvas, 3, 3, 18, 18);
                for (int i = 0; i < 8; i++)
                {
                    double angle = i * Math.PI / 4.0;
                    AddLine(visual, canvas,
                        12 + Math.Cos(angle) * 4, 12 + Math.Sin(angle) * 4,
                        12 + Math.Cos(angle) * 8.6, 12 + Math.Sin(angle) * 8.6);
                }

                AddEllipse(visual, canvas, 10.4, 10.4, 3.2, 3.2, filled: true);
                break;

            case "lightning":
                AddBolt(visual, canvas);
                break;

            case "touch":
                AddEllipse(visual, canvas, 10.5, 10.5, 3, 3, filled: true);
                AddLine(visual, canvas, 10, 12, 3, 12);
                AddPolyline(visual, canvas, 1.8,
                    new Point(6, 9), new Point(3, 12), new Point(6, 15));
                AddLine(visual, canvas, 14, 12, 21, 12);
                AddPolyline(visual, canvas, 1.8,
                    new Point(18, 9), new Point(21, 12), new Point(18, 15));
                break;

            case "keycap":
                AddRect(visual, canvas, 3.5, 5.5, 17, 13, 3);
                AddEllipse(visual, canvas, 10.4, 10.4, 3.2, 3.2, filled: true);
                break;

            case "marquee":
                AddChevron(visual, canvas, 4);
                AddChevron(visual, canvas, 10);
                AddChevron(visual, canvas, 16);
                break;

            case "aurora":
                AddPolyline(visual, canvas, 1.8,
                    new Point(2, 8), new Point(7, 5), new Point(12, 9),
                    new Point(17, 5), new Point(22, 8));
                AddPolyline(visual, canvas, 1.8, 0.75,
                    new Point(2, 13), new Point(7, 10), new Point(12, 14),
                    new Point(17, 10), new Point(22, 13));
                AddPolyline(visual, canvas, 1.8, 0.5,
                    new Point(2, 18), new Point(7, 15), new Point(12, 19),
                    new Point(17, 15), new Point(22, 18));
                break;

            case "firework":
                for (int i = 0; i < 8; i++)
                {
                    double angle = i * Math.PI / 4.0;
                    AddLine(visual, canvas,
                        12 + Math.Cos(angle) * 3.2, 12 + Math.Sin(angle) * 3.2,
                        12 + Math.Cos(angle) * 8.2, 12 + Math.Sin(angle) * 8.2);
                    AddEllipse(visual, canvas,
                        12 + Math.Cos(angle) * 9.2 - 1, 12 + Math.Sin(angle) * 9.2 - 1,
                        2, 2, filled: true);
                }

                break;

            case "esports":
                AddRect(visual, canvas, 3.5, 3.5, 7, 7, 2);
                AddRect(visual, canvas, 13.5, 3.5, 7, 7, 2);
                AddRect(visual, canvas, 3.5, 13.5, 7, 7, 2, filled: true);
                AddRect(visual, canvas, 13.5, 13.5, 7, 7, 2);
                break;

            case "devour":
                AddArc(visual, canvas, 10.5, 12, 7.5, 120, 420);
                AddEllipse(visual, canvas, 17.2, 10.8, 3.2, 3.2, filled: true);
                AddLine(visual, canvas, 16.2, 7.5, 18.8, 5.5);
                break;

            case "flash":
                AddBolt(visual, canvas);
                AddLine(visual, canvas, 3.5, 5.5, 5.8, 7.8);
                AddLine(visual, canvas, 20.5, 5.5, 18.2, 7.8);
                AddLine(visual, canvas, 3.5, 18.5, 5.8, 16.2);
                AddLine(visual, canvas, 20.5, 18.5, 18.2, 16.2);
                break;

            case "mix":
                AddArc(visual, canvas, 9, 12, 6.5, 90, 450);
                AddArc(visual, canvas, 15, 12, 6.5, 270, 630);
                AddEllipse(visual, canvas, 10.6, 10.6, 2.8, 2.8, filled: true);
                break;

            case "thinking":
                AddArc(visual, canvas, 12, 12, 8.5, 200, 500);
                AddArc(visual, canvas, 12, 12, 5.5, 200, 500);
                AddEllipse(visual, canvas, 10.4, 10.4, 3.2, 3.2, filled: true);
                break;

            case "colorfulwave":
                AddPolyline(visual, canvas, 1.8,
                    new Point(1.8, 8), new Point(6, 5), new Point(10, 11),
                    new Point(14, 5), new Point(18, 11), new Point(22.2, 8));
                AddPolyline(visual, canvas, 1.8, 0.72,
                    new Point(1.8, 14), new Point(6, 11), new Point(10, 17),
                    new Point(14, 11), new Point(18, 17), new Point(22.2, 14));
                AddPolyline(visual, canvas, 1.8, 0.48,
                    new Point(1.8, 20), new Point(6, 17), new Point(10, 23),
                    new Point(14, 17), new Point(18, 23), new Point(22.2, 20));
                break;

            case "music":
                AddLine(visual, canvas, 6.5, 13, 6.5, 18.5, 2.4);
                AddLine(visual, canvas, 12, 6.5, 12, 18.5, 2.4);
                AddLine(visual, canvas, 17.5, 10.5, 17.5, 18.5, 2.4);
                AddEllipse(visual, canvas, 5.3, 17.2, 2.4, 2.4, filled: true);
                AddEllipse(visual, canvas, 10.8, 17.2, 2.4, 2.4, filled: true);
                AddEllipse(visual, canvas, 16.3, 17.2, 2.4, 2.4, filled: true);
                break;

            default:
                AddEllipse(visual, canvas, 6, 6, 12, 12, filled: true);
                break;
        }
    }

    private static void AddLine(EffectIconVisual visual, Canvas canvas,
        double x1, double y1, double x2, double y2, double thickness = 1.7)
    {
        AddPolyline(visual, canvas, thickness, new Point(x1, y1), new Point(x2, y2));
    }

    private static void AddPolyline(EffectIconVisual visual, Canvas canvas, double thickness,
        params Point[] points) => AddPolyline(visual, canvas, thickness, 1.0, points);

    private static void AddPolyline(EffectIconVisual visual, Canvas canvas, double thickness,
        double opacity, params Point[] points)
    {
        var line = new Polyline
        {
            StrokeThickness = thickness,
            StrokeLineJoin = PenLineJoin.Round,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Opacity = opacity
        };

        foreach (Point point in points)
        {
            line.Points.Add(point);
        }

        canvas.Children.Add(line);
        visual.AddStroke(line);
    }

    private static void AddEllipse(EffectIconVisual visual, Canvas canvas,
        double left, double top, double width, double height,
        bool filled = false, double opacity = 1.0)
    {
        var ellipse = new Ellipse
        {
            Width = width,
            Height = height,
            StrokeThickness = filled ? 0 : 1.6,
            Fill = filled ? new SolidColorBrush(Microsoft.UI.Colors.White) : null,
            Opacity = opacity
        };

        Canvas.SetLeft(ellipse, left);
        Canvas.SetTop(ellipse, top);
        canvas.Children.Add(ellipse);
        if (filled)
        {
            visual.AddFill(ellipse);
        }
        else
        {
            visual.AddStroke(ellipse);
        }
    }

    private static void AddRect(EffectIconVisual visual, Canvas canvas,
        double left, double top, double width, double height, double radius,
        bool filled = false)
    {
        var rect = new Rectangle
        {
            Width = width,
            Height = height,
            RadiusX = radius,
            RadiusY = radius,
            StrokeThickness = filled ? 0 : 1.6,
            Fill = filled ? new SolidColorBrush(Microsoft.UI.Colors.White) : null
        };

        Canvas.SetLeft(rect, left);
        Canvas.SetTop(rect, top);
        canvas.Children.Add(rect);
        if (filled)
        {
            visual.AddFill(rect);
        }
        else
        {
            visual.AddStroke(rect);
        }
    }

    private static void AddArc(EffectIconVisual visual, Canvas canvas,
        double cx, double cy, double radius, double startDeg, double endDeg)
    {
        var points = new List<Point>();
        for (int i = 0; i <= 24; i++)
        {
            double angle = (startDeg + (endDeg - startDeg) * i / 24.0) * Math.PI / 180.0;
            points.Add(new Point(cx + radius * Math.Cos(angle), cy + radius * Math.Sin(angle)));
        }

        AddPolyline(visual, canvas, 1.7, points.ToArray());
    }

    private static void AddStar(EffectIconVisual visual, Canvas canvas,
        double cx, double cy, double outer, double inner)
    {
        var star = new Polygon();
        for (int i = 0; i < 8; i++)
        {
            double angle = (-90 + i * 45) * Math.PI / 180.0;
            double radius = i % 2 == 0 ? outer : inner;
            star.Points.Add(new Point(cx + Math.Cos(angle) * radius, cy + Math.Sin(angle) * radius));
        }

        canvas.Children.Add(star);
        visual.AddFill(star);
    }

    private static void AddFlame(EffectIconVisual visual, Canvas canvas)
    {
        var figure = new PathFigure
        {
            StartPoint = new Point(12, 2),
            IsClosed = true
        };
        figure.Segments.Add(new BezierSegment
        {
            Point1 = new Point(7, 8),
            Point2 = new Point(9, 12),
            Point3 = new Point(12, 21)
        });
        figure.Segments.Add(new BezierSegment
        {
            Point1 = new Point(15, 12),
            Point2 = new Point(17, 8),
            Point3 = new Point(12, 2)
        });

        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        var path = new Path { Data = geometry };
        canvas.Children.Add(path);
        visual.AddFill(path);
    }

    private static void AddBolt(EffectIconVisual visual, Canvas canvas)
    {
        var figure = new PathFigure
        {
            StartPoint = new Point(13, 2),
            IsClosed = true
        };
        figure.Segments.Add(new LineSegment { Point = new Point(5, 13) });
        figure.Segments.Add(new LineSegment { Point = new Point(11, 13) });
        figure.Segments.Add(new LineSegment { Point = new Point(9, 22) });
        figure.Segments.Add(new LineSegment { Point = new Point(19, 9) });
        figure.Segments.Add(new LineSegment { Point = new Point(12, 9) });

        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        var path = new Path { Data = geometry };
        canvas.Children.Add(path);
        visual.AddFill(path);
    }

    private static void AddChevron(EffectIconVisual visual, Canvas canvas, double left)
    {
        AddPolyline(visual, canvas, 1.8,
            new Point(left, 6), new Point(left + 4.5, 12), new Point(left, 18));
    }
}
