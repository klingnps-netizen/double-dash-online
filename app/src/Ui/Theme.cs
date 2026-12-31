using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Ddo.Ui
{
    /// <summary>How good or bad something is; drives the green / amber / red colours.</summary>
    public enum Tone
    {
        Neutral = 0,
        Good = 1,
        Fair = 2,
        Poor = 3,
        Dim = 4
    }

    /// <summary>
    /// The look: a dark asphalt-blue background, racing yellow and orange accents, bold slanted
    /// headings. All of it is drawn here in code - no artwork, logos or fonts from the game.
    /// The reference canvas is 1280 x 720; the window scales it.
    /// </summary>
    internal static class Theme
    {
        public const double ScreenWidth = 1280;
        public const double ScreenHeight = 720;
        /// <summary>Put in a TextBlock's Tag to tell the layout audit that an ellipsis is acceptable there.</summary>
        public const string TrimOk = "trim-ok";

        public static readonly Color BgTopColor = Color.FromRgb(0x09, 0x0C, 0x1A);
        public static readonly Color BgBottomColor = Color.FromRgb(0x16, 0x1D, 0x3E);
        public static readonly Color PanelColor = Color.FromRgb(0x17, 0x1E, 0x40);
        public static readonly Color PanelHiColor = Color.FromRgb(0x2A, 0x36, 0x74);
        public static readonly Color WellColor = Color.FromRgb(0x0E, 0x13, 0x2A);
        public static readonly Color LineColor = Color.FromRgb(0x2F, 0x3B, 0x74);
        public static readonly Color AccentColor = Color.FromRgb(0xFF, 0xC8, 0x1E);
        public static readonly Color Accent2Color = Color.FromRgb(0xFF, 0x7A, 0x1A);
        public static readonly Color GoodColor = Color.FromRgb(0x3D, 0xDC, 0x84);
        public static readonly Color FairColor = Color.FromRgb(0xFF, 0xB0, 0x20);
        public static readonly Color PoorColor = Color.FromRgb(0xFF, 0x5E, 0x5E);
        public static readonly Color TextColor = Color.FromRgb(0xF4, 0xF6, 0xFF);
        public static readonly Color Text2Color = Color.FromRgb(0xB8, 0xC1, 0xE4);
        public static readonly Color DimColor = Color.FromRgb(0x80, 0x8A, 0xB4);
        public static readonly Color InkColor = Color.FromRgb(0x1A, 0x12, 0x04);
        public static readonly Color DangerColor = Color.FromRgb(0x4A, 0x1C, 0x2A);

        public static readonly Brush PanelBrush = Solid(PanelColor);
        public static readonly Brush PanelHiBrush = Solid(PanelHiColor);
        public static readonly Brush WellBrush = Solid(WellColor);
        public static readonly Brush LineBrush = Solid(LineColor);
        public static readonly Brush AccentBrush = Solid(AccentColor);
        public static readonly Brush Accent2Brush = Solid(Accent2Color);
        public static readonly Brush GoodBrush = Solid(GoodColor);
        public static readonly Brush FairBrush = Solid(FairColor);
        public static readonly Brush PoorBrush = Solid(PoorColor);
        public static readonly Brush TextBrush = Solid(TextColor);
        public static readonly Brush Text2Brush = Solid(Text2Color);
        public static readonly Brush DimBrush = Solid(DimColor);
        public static readonly Brush InkBrush = Solid(InkColor);
        public static readonly Brush DangerBrush = Solid(DangerColor);
        public static readonly Brush ClearBrush = Solid(Color.FromArgb(0, 0, 0, 0));
        public static readonly Brush ShadeBrush = Solid(Color.FromArgb(0xC8, 0x04, 0x06, 0x10));
        public static readonly Brush HeroBrush = Gradient(AccentColor, Accent2Color, 0);
        public static readonly Brush HeroDimBrush = Gradient(Color.FromRgb(0xD9, 0xA6, 0x12), Color.FromRgb(0xD0, 0x60, 0x10), 0);

        public static readonly FontFamily DisplayFont = new FontFamily("Bahnschrift, Segoe UI");
        public static readonly FontFamily BodyFont = new FontFamily("Segoe UI");
        public static readonly FontFamily CodeFont = new FontFamily("Consolas, Courier New");

        public static Brush Solid(Color color)
        {
            SolidColorBrush brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }

        public static Brush Gradient(Color from, Color to, double angle)
        {
            LinearGradientBrush brush = new LinearGradientBrush(from, to, angle);
            brush.Freeze();
            return brush;
        }

        public static Brush ToneBrush(Tone tone)
        {
            switch (tone)
            {
                case Tone.Good: return GoodBrush;
                case Tone.Fair: return FairBrush;
                case Tone.Poor: return PoorBrush;
                case Tone.Dim: return DimBrush;
                default: return Text2Brush;
            }
        }

        /// <summary>Plain body text on one line.</summary>
        public static TextBlock Text(string text, double size, Brush brush)
        {
            TextBlock block = new TextBlock();
            block.Text = text ?? "";
            block.FontFamily = BodyFont;
            block.FontSize = size;
            block.Foreground = brush;
            block.VerticalAlignment = VerticalAlignment.Center;
            return block;
        }

        /// <summary>Body text that wraps inside its container.</summary>
        public static TextBlock Wrapped(string text, double size, Brush brush)
        {
            TextBlock block = Text(text, size, brush);
            block.TextWrapping = TextWrapping.Wrap;
            block.VerticalAlignment = VerticalAlignment.Top;
            block.LineHeight = Math.Round(size * 1.38);
            block.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
            return block;
        }

        /// <summary>Bold body text.</summary>
        public static TextBlock Strong(string text, double size, Brush brush)
        {
            TextBlock block = Text(text, size, brush);
            block.FontWeight = FontWeights.SemiBold;
            return block;
        }

        /// <summary>The slanted, heavy heading face.</summary>
        public static TextBlock Heading(string text, double size, Brush brush)
        {
            TextBlock block = new TextBlock();
            block.Text = text ?? "";
            block.FontFamily = DisplayFont;
            block.FontSize = size;
            block.FontWeight = FontWeights.Bold;
            block.FontStyle = FontStyles.Italic;
            block.Foreground = brush;
            block.VerticalAlignment = VerticalAlignment.Center;
            return block;
        }

        /// <summary>Small spaced-out capitals above a group ("CONNECTIONS").</summary>
        public static TextBlock Caption(string text)
        {
            TextBlock block = new TextBlock();
            block.Text = text ?? "";
            block.FontFamily = DisplayFont;
            block.FontSize = 13;
            block.FontWeight = FontWeights.Bold;
            block.Foreground = AccentBrush;
            block.VerticalAlignment = VerticalAlignment.Center;
            return block;
        }

        /// <summary>A rounded panel.</summary>
        public static Border Panel(UIElement child)
        {
            Border border = new Border();
            border.Background = PanelBrush;
            border.BorderBrush = LineBrush;
            border.BorderThickness = new Thickness(1.5);
            border.CornerRadius = new CornerRadius(12);
            border.Padding = new Thickness(18, 14, 18, 14);
            border.Child = child;
            return border;
        }

        public static double MeasureWidth(string text, FontFamily family, double size, FontWeight weight, FontStyle style)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            FormattedText formatted = Format(text, family, size, weight, style);
            return formatted.WidthIncludingTrailingWhitespace;
        }

        public static double MeasureWrappedHeight(string text, FontFamily family, double size, FontWeight weight, FontStyle style,
            double width, double lineHeight)
        {
            if (string.IsNullOrEmpty(text) || width <= 0) return 0;
            FormattedText formatted = Format(text, family, size, weight, style);
            formatted.MaxTextWidth = width;
            if (!double.IsNaN(lineHeight) && lineHeight > 0) formatted.LineHeight = lineHeight;
            return formatted.Height;
        }

        private static FormattedText Format(string text, FontFamily family, double size, FontWeight weight, FontStyle style)
        {
            Typeface typeface = new Typeface(family, style, weight, FontStretches.Normal);
            return new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, size, Brushes.White, 1.0);
        }

        /// <summary>
        /// Makes a name fit a fixed width: the largest size from maxSize down to minSize that fits on
        /// one line; if even minSize is too wide, minSize on two lines. Never cuts a name off.
        /// </summary>
        public static void FitName(TextBlock block, string text, double maxWidth, double maxSize, double minSize)
        {
            block.Text = text ?? "";
            block.TextWrapping = TextWrapping.NoWrap;
            double size = maxSize;
            while (size > minSize && MeasureWidth(block.Text, block.FontFamily, size, block.FontWeight, block.FontStyle) > maxWidth)
            {
                size -= 1;
            }
            block.FontSize = size;
            if (MeasureWidth(block.Text, block.FontFamily, size, block.FontWeight, block.FontStyle) > maxWidth)
            {
                block.TextWrapping = TextWrapping.Wrap;
                block.LineHeight = Math.Round(size * 1.2);
                block.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
            }
            block.MaxWidth = maxWidth;
        }
    }

    /// <summary>The background: night-asphalt gradient, three speed slashes and a chequered edge.</summary>
    internal sealed class Backdrop : FrameworkElement
    {
        private static readonly Brush Base = Theme.Gradient(Theme.BgTopColor, Theme.BgBottomColor, 90);
        private static readonly Brush SlashA = Theme.Solid(Color.FromArgb(0x16, 0xFF, 0xC8, 0x1E));
        private static readonly Brush SlashB = Theme.Solid(Color.FromArgb(0x12, 0xFF, 0x7A, 0x1A));
        private static readonly Brush SlashC = Theme.Solid(Color.FromArgb(0x0A, 0xFF, 0xFF, 0xFF));
        private static readonly Brush Check = Theme.Solid(Color.FromArgb(0x1C, 0xFF, 0xFF, 0xFF));
        private static readonly Brush Line = Theme.Solid(Color.FromArgb(0x50, 0xFF, 0xC8, 0x1E));

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth;
            double h = ActualHeight;
            dc.DrawRectangle(Base, null, new Rect(0, 0, w, h));

            // Speed slashes leaning the way the headings lean.
            Slash(dc, SlashC, w * 0.52, 150, h);
            Slash(dc, SlashB, w * 0.70, 110, h);
            Slash(dc, SlashA, w * 0.84, 70, h);

            // Chequered strip along the top edge: two rows, alternating.
            const double cell = 10;
            for (int row = 0; row < 2; row++)
            {
                for (double x = (row % 2) * cell; x < w; x += cell * 2)
                {
                    dc.DrawRectangle(Check, null, new Rect(x, row * cell, cell, cell));
                }
            }
            dc.DrawRectangle(Line, null, new Rect(0, cell * 2, w, 2));
        }

        private static void Slash(DrawingContext dc, Brush brush, double x, double width, double height)
        {
            const double lean = 190;
            StreamGeometry geometry = new StreamGeometry();
            using (StreamGeometryContext context = geometry.Open())
            {
                context.BeginFigure(new Point(x + lean, 0), true, true);
                context.LineTo(new Point(x + lean + width, 0), true, false);
                context.LineTo(new Point(x + width, height), true, false);
                context.LineTo(new Point(x, height), true, false);
            }
            geometry.Freeze();
            dc.DrawGeometry(brush, null, geometry);
        }
    }
}
