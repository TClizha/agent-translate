using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using WpfMath.Parsers;
using WpfMath.Rendering;
using XamlMath;
using WpfBrush = System.Windows.Media.Brush;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfColor = System.Windows.Media.Color;
using WpfFontFamily = System.Windows.Media.FontFamily;
using WpfImage = System.Windows.Controls.Image;

namespace AgyTranslate.Services;

public static partial class MathMarkdownRenderer
{
    private static readonly WpfBrush TextPrimaryBrush = new SolidColorBrush(WpfColor.FromRgb(241, 245, 249));
    private static readonly WpfBrush MathInkBrush = new SolidColorBrush(WpfColor.FromRgb(248, 250, 252));
    private static readonly WpfBrush FallbackMathBrush = new SolidColorBrush(WpfColor.FromRgb(125, 211, 252));
    private static readonly WpfBrush BlockBgBrush = new SolidColorBrush(WpfColor.FromRgb(20, 26, 38));
    private static readonly WpfBrush BlockBorderBrush = new SolidColorBrush(WpfColor.FromRgb(45, 58, 82));
    private static readonly WpfFontFamily UiFont = new("Microsoft YaHei UI");
    private static readonly WpfFontFamily MonoFont = new("Consolas");

    static MathMarkdownRenderer()
    {
        TextPrimaryBrush.Freeze();
        MathInkBrush.Freeze();
        FallbackMathBrush.Freeze();
        BlockBgBrush.Freeze();
        BlockBorderBrush.Freeze();
    }

    public static bool ContainsMathOrRichMarkdown(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        return BlockMathRegex().IsMatch(text) || InlineTokenRegex().IsMatch(text);
    }

    public static FlowDocument Render(string text)
    {
        var doc = new FlowDocument
        {
            PagePadding = new Thickness(2),
            FontFamily = UiFont,
            FontSize = 14.5,
            Foreground = TextPrimaryBrush,
            LineHeight = 24
        };

        if (string.IsNullOrEmpty(text)) return doc;

        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var segments = SplitBlockMath(normalized);

        foreach (var (isBlockMath, content) in segments)
        {
            if (isBlockMath)
            {
                doc.Blocks.Add(BuildBlockMathParagraph(content.Trim()));
            }
            else
            {
                var lines = content.Split('\n');
                foreach (var rawLine in lines)
                {
                    if (string.IsNullOrWhiteSpace(rawLine)) continue;
                    doc.Blocks.Add(BuildInlineParagraph(rawLine));
                }
            }
        }

        return doc;
    }

    private static List<(bool IsBlockMath, string Content)> SplitBlockMath(string text)
    {
        var list = new List<(bool, string)>();
        var matches = BlockMathRegex().Matches(text);
        int cursor = 0;

        foreach (Match m in matches)
        {
            if (m.Index > cursor)
                list.Add((false, text[cursor..m.Index]));

            var formula = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
            list.Add((true, formula));
            cursor = m.Index + m.Length;
        }

        if (cursor < text.Length)
            list.Add((false, text[cursor..]));

        return list;
    }

    private static Block BuildBlockMathParagraph(string latex)
    {
        var (formulaLatex, tagText) = ExtractEquationTag(latex);
        var rendered = TryRenderBlockFormulaElement(formulaLatex);
        if (rendered != null)
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            if (!string.IsNullOrEmpty(tagText))
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var scroller = new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = new ContentControl
                {
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Content = rendered
                }
            };
            Grid.SetColumn(scroller, 0);
            grid.Children.Add(scroller);

            if (!string.IsNullOrEmpty(tagText))
            {
                var tagLabel = new TextBlock
                {
                    Text = tagText,
                    Foreground = new SolidColorBrush(WpfColor.FromRgb(148, 163, 184)),
                    FontFamily = UiFont,
                    FontSize = 13.5,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(12, 0, 2, 0)
                };
                Grid.SetColumn(tagLabel, 1);
                grid.Children.Add(tagLabel);
            }

            var card = new Border
            {
                Background = BlockBgBrush,
                BorderBrush = BlockBorderBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(12, 10, 12, 10),
                Margin = new Thickness(0, 4, 0, 6),
                HorizontalAlignment = System.Windows.HorizontalAlignment.Stretch,
                ToolTip = latex,
                Child = grid
            };
            return new BlockUIContainer(card) { Margin = new Thickness(0, 2, 0, 4) };
        }

        var fallback = new Paragraph(new Run(latex)
        {
            FontFamily = MonoFont,
            FontSize = 13,
            Foreground = FallbackMathBrush
        })
        {
            Margin = new Thickness(0, 4, 0, 6),
            Padding = new Thickness(10, 6, 10, 6),
            Background = BlockBgBrush
        };
        return fallback;
    }

    private static FrameworkElement? TryRenderBlockFormulaElement(string rawLatex)
    {
        // First try rendering directly
        var single = TryRenderFormulaElement(rawLatex, fontSize: 22.0, style: TexStyle.Display);
        if (single != null) return single;

        // If it's a multi-line aligned/align/gather block, split on \\ and render each line cleanly
        var stripped = AlignEnvStartRegex().Replace(rawLatex, string.Empty);
        stripped = AlignEnvEndRegex().Replace(stripped, string.Empty);
        if (!stripped.Contains(@"\\")) return null;

        var lines = stripped.Split(@"\\", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length == 0) return null;

        var stack = new StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Vertical,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center
        };

        foreach (var rawLine in lines)
        {
            var lineLatex = rawLine.Replace("&=", "=").Replace("&", " ").Trim();
            if (string.IsNullOrEmpty(lineLatex)) continue;
            var elem = TryRenderFormulaElement(lineLatex, fontSize: 20.0, style: TexStyle.Display);
            if (elem == null) return null;
            elem.Margin = new Thickness(0, 4, 0, 4);
            elem.HorizontalAlignment = System.Windows.HorizontalAlignment.Center;
            stack.Children.Add(elem);
        }

        return stack.Children.Count > 0 ? stack : null;
    }

    private static Paragraph BuildInlineParagraph(string line)
    {
        var p = new Paragraph
        {
            Margin = new Thickness(0, 0, 0, 6),
            LineHeight = 25
        };

        var matches = InlineTokenRegex().Matches(line);
        int cursor = 0;

        foreach (Match m in matches)
        {
            if (m.Index > cursor)
            {
                p.Inlines.Add(new Run(line[cursor..m.Index]));
            }

            if (m.Groups["math1"].Success || m.Groups["math2"].Success)
            {
                var latex = (m.Groups["math1"].Success ? m.Groups["math1"].Value : m.Groups["math2"].Value).Trim();
                var rendered = TryRenderFormulaElement(latex, fontSize: 16.5, style: TexStyle.Text);
                if (rendered != null)
                {
                    rendered.Margin = new Thickness(2, 0, 2, -2);
                    p.Inlines.Add(new InlineUIContainer(rendered)
                    {
                        BaselineAlignment = BaselineAlignment.Center
                    });
                }
                else
                {
                    p.Inlines.Add(new Run(latex)
                    {
                        FontFamily = MonoFont,
                        FontSize = 13,
                        Foreground = FallbackMathBrush
                    });
                }
            }
            else if (m.Groups["bold"].Success)
            {
                p.Inlines.Add(new Bold(new Run(m.Groups["bold"].Value)));
            }

            cursor = m.Index + m.Length;
        }

        if (cursor < line.Length)
        {
            p.Inlines.Add(new Run(line[cursor..]));
        }

        return p;
    }

    private static FrameworkElement? TryRenderFormulaElement(string rawLatex, double fontSize, TexStyle style)
    {
        if (string.IsNullOrWhiteSpace(rawLatex)) return null;
        try
        {
            var cleaned = PreprocessForWpfMath(rawLatex);
            var parser = WpfTeXFormulaParser.Instance;
            var formula = parser.Parse(cleaned);
            var env = WpfTeXEnvironment.Create(style, fontSize, "Arial");
            // In WpfMath 2.x, RenderToGeometry requires the actual pixel scale (fontSize), not 1.0
            var geometry = formula.RenderToGeometry(env, scale: fontSize, x: 0, y: 0);
            if (geometry == null || geometry.Bounds.IsEmpty || geometry.Bounds.Width <= 0 || geometry.Bounds.Height <= 0)
                return null;

            var drawing = new GeometryDrawing(MathInkBrush, null, geometry);
            var drawingImage = new DrawingImage(drawing);
            drawingImage.Freeze();

            return new WpfImage
            {
                Source = drawingImage,
                Stretch = Stretch.Uniform,
                Width = geometry.Bounds.Width,
                Height = geometry.Bounds.Height,
                SnapsToDevicePixels = true,
                ToolTip = rawLatex
            };
        }
        catch
        {
            return null;
        }
    }

    private static (string Formula, string? Tag) ExtractEquationTag(string latex)
    {
        var m = TagRegex().Match(latex);
        if (!m.Success) return (latex, null);

        var isStarred = m.Groups["star"].Value == "*";
        var rawTag = m.Groups["tag"].Value.Trim();
        var displayTag = isStarred ? rawTag : $"({rawTag})";
        var stripped = TagRegex().Replace(latex, string.Empty).Trim();
        return (stripped, displayTag);
    }

    private static string PreprocessForWpfMath(string latex)
    {
        var s = latex.Trim();

        // Strip equation metadata macros unsupported by WpfMath
        s = TagRegex().Replace(s, string.Empty);
        s = LabelRegex().Replace(s, string.Empty);
        s = s.Replace(@"\nonumber", string.Empty)
             .Replace(@"\notag", string.Empty)
             .Replace(@"\displaystyle", string.Empty)
             .Replace(@"\limits", string.Empty);

        // Unwrap equation environments
        s = EquationEnvRegex().Replace(s, string.Empty);

        // Normalize common AMS/LaTeX commands to WpfMath equivalents
        s = s.Replace(@"\dfrac", @"\frac")
             .Replace(@"\tfrac", @"\frac")
             .Replace(@"\text{", @"\mathrm{")
             .Replace(@"\textbf{", @"\mathbf{")
             .Replace(@"\textit{", @"\mathit{")
             .Replace(@"\operatorname{", @"\mathrm{")
             .Replace(@"\left", string.Empty)
             .Replace(@"\right", string.Empty)
             .Replace(@"\qquad", @"\;\;")
             .Replace(@"\quad", @"\;")
             .Replace(@"\,", " ")
             .Replace(@"\;", " ")
             .Replace(@"\colon", ":")
             .Replace(@"\mid", "|");

        return s.Trim();
    }

    [GeneratedRegex(@"\\tag(?<star>\*?)\{(?<tag>[^{}]+)\}", RegexOptions.Compiled)]
    private static partial Regex TagRegex();

    [GeneratedRegex(@"\\label\{[^{}]+\}", RegexOptions.Compiled)]
    private static partial Regex LabelRegex();

    [GeneratedRegex(@"\\(?:begin|end)\{(?:equation|displaymath)\*?\}", RegexOptions.Compiled)]
    private static partial Regex EquationEnvRegex();

    [GeneratedRegex(@"\\begin\{(?:aligned|align|gather|multline)\*?\}", RegexOptions.Compiled)]
    private static partial Regex AlignEnvStartRegex();

    [GeneratedRegex(@"\\end\{(?:aligned|align|gather|multline)\*?\}", RegexOptions.Compiled)]
    private static partial Regex AlignEnvEndRegex();

    [GeneratedRegex(@"\$\$([\s\S]+?)\$\$|\\\[([\s\S]+?)\\\]", RegexOptions.Compiled)]
    private static partial Regex BlockMathRegex();

    [GeneratedRegex(@"(?<!\$)\$(?!\$)(?!\s)(?<math1>(?![0-9]+(?:\.[0-9]+)?\s+[^=+\-*/^_\\])[^\$\n]+?)(?<!\s)\$(?!\$)|\\\((?<math2>.+?)\\\)|\*\*(?<bold>[^*\n]+?)\*\*", RegexOptions.Compiled)]
    private static partial Regex InlineTokenRegex();
}
