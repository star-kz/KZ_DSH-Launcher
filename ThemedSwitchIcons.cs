using System;
using System.Collections.Generic;
using System.Windows.Media;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;

namespace K_launcher;

internal static class ThemedSwitchIcons
{
    private static readonly Dictionary<string, (ImageSource Day, ImageSource Night)> Icons = new(StringComparer.OrdinalIgnoreCase)
    {
        ["pink"] = Pair(Pink),
        ["gold"] = Pair(Gold),
        ["green"] = Pair(Green),
        ["blue"] = Pair(Blue)
    };

    public static ImageSource Get(string editionId, bool day)
    {
        if (editionId is null || !Icons.TryGetValue(editionId, out var pair))
            pair = Icons["pink"];
        return day ? pair.Day : pair.Night;
    }

    private static (ImageSource, ImageSource) Pair(Action<DrawingContext, bool> paint)
    {
        DrawingImage Make(bool day)
        {
            var group = new DrawingGroup();
            using (var dc = group.Open())
                paint(dc, day);
            var image = new DrawingImage(group);
            image.Freeze();
            return image;
        }
        return (Make(true), Make(false));
    }

    private static Brush Ink(string hex) => new SolidColorBrush((Color)System.Windows.Media.ColorConverter.ConvertFromString(hex));

    private static void Disc(DrawingContext dc, string field, string rim)
    {
        dc.DrawEllipse(Ink(field), new Pen(Ink(rim), 1.5), new Point(20, 20), 19.25, 19.25);
    }

    private static void Shape(DrawingContext dc, string path, string fill) =>
        dc.DrawGeometry(Ink(fill), null, Geometry.Parse(path));

    private static void Stroke(DrawingContext dc, string path, string ink, double width) =>
        dc.DrawGeometry(null, new Pen(Ink(ink), width) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round }, Geometry.Parse(path));

    private static void Flower(DrawingContext dc, double x, double y, double scale, string petals, string heart)
    {
        dc.PushTransform(new TranslateTransform(x, y));
        dc.PushTransform(new ScaleTransform(scale, scale));
        var petal = Geometry.Parse("M 0,-4 C -5,-6 -5,-13 -1.7,-14 L 0,-12.5 1.7,-14 C 5,-13 5,-6 0,-4 Z");
        var brush = Ink(petals);
        for (int i = 0; i < 8; i++)
        {
            dc.PushTransform(new RotateTransform(45 * i));
            dc.DrawGeometry(brush, null, petal);
            dc.Pop();
        }
        dc.DrawEllipse(Ink(heart), null, new Point(), 4.8, 4.8);
        dc.Pop();
        dc.Pop();
    }

    private static void Crescent(DrawingContext dc, string fill) =>
        Shape(dc, "M 22,7 C 15,12 15,20 21,24 C 24,26 28,26 32,24 C 29,32 20,35 13,30 C 4,24 6,10 17,7.3 Q 20,6.5 22,7 Z", fill);

    private static void Pink(DrawingContext dc, bool day)
    {
        Disc(dc, day ? "#FFE5E3" : "#46263F", day ? "#BA7784" : "#A87491");
        if (day)
        {
            Flower(dc, 20, 20, 1, "#AE4265", "#FFCC61");
            dc.DrawEllipse(null, new Pen(Ink("#84424D"), 1.3), new Point(20, 20), 4.8, 4.8);
        }
        else
        {
            Crescent(dc, "#FFE3C3");
            Flower(dc, 27.5, 15, 0.43, "#FF98BD", "#FFE0A5");
        }
    }

    private static void Gold(DrawingContext dc, bool day)
    {
        Disc(dc, day ? "#F4DEAB" : "#2B272A", day ? "#A57C41" : "#BE965E");
        if (day)
        {
            var ray = Geometry.Parse("M 18.7,11 L 20,4.5 21.3,11 Z");
            var brass = Ink("#855423");
            for (int i = 0; i < 12; i++)
            {
                dc.PushTransform(new RotateTransform(i * 30, 20, 20));
                dc.DrawGeometry(brass, null, ray);
                dc.Pop();
            }
            dc.DrawEllipse(Ink("#BC741D"), new Pen(brass, 1.5), new Point(20, 20), 6.9, 6.9);
            dc.DrawEllipse(Ink("#FFDA78"), null, new Point(20, 20), 4.5, 4.5);
        }
        else
        {
            Crescent(dc, "#F3C670");
            Shape(dc, "M 27,7 L 30,13 27,19 24,13 Z", "#FFE6A6");
            Stroke(dc, "M 8,27 Q 15,40 29,31", "#B68B54", 1.3);
        }
    }

    private static void Green(DrawingContext dc, bool day)
    {
        Disc(dc, day ? "#E8EED7" : "#213F37", day ? "#83A486" : "#779D81");
        if (day)
        {
            dc.DrawEllipse(Ink("#EDB847"), new Pen(Ink("#896330"), 1.4), new Point(20, 14), 5.5, 5.5);
            Stroke(dc, "M 20,4.5 V 6 M 11,7 L 12.6,8.5 M 27.4,8.5 L 29,7 M 9,14 H 11 M 29,14 H 31", "#927339", 1.6);
        }
        else
        {
            Shape(dc, "M 22,6 C 18,10 18.5,15 22,17.5 Q 25.5,20 29,18 C 26,24 17.5,24 14,18 C 10,11 15,5.5 22,6 Z", "#ECF1BE");
        }
        string leaf = day ? "#376C49" : "#9ED29D";
        Shape(dc, "M 20,31 Q 10,30 7,21 Q 18,20 20,31 Z M 20,29 Q 22,21 33,21 Q 30,30 20,29 Z", leaf);
        Stroke(dc, "M 20,34 Q 20,29 24,26", leaf, 1.8);
    }

    private static void Blue(DrawingContext dc, bool day)
    {
        Disc(dc, day ? "#D8EDF6" : "#16354D", day ? "#6994AD" : "#6793AF");
        string dial = day ? "#295873" : "#A4D5E8";
        Stroke(dc, "M 6,19 A 14,14 0 0 1 34,19 M 9,12 L 11,13 M 20,5 V 8 M 31,12 L 29,13", dial, 1.4);
        if (day)
        {
            dc.DrawEllipse(Ink("#FFBD56"), new Pen(Ink("#775227"), 1.4), new Point(20, 18), 5.5, 5.5);
        }
        else
        {
            Shape(dc, "M 22,10 C 18,14 19,19 23,20 Q 25,21 27,20 C 24,26 16,25 14,20 C 11,14 16,9 22,10 Z", "#FFE6AA");
        }
        Stroke(dc, "M 6.5,24 H 13 L 16,27 H 24 L 27,24 H 33.5 M 16,31 H 24", dial, 1.9);
    }
}
