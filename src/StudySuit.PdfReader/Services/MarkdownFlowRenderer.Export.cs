using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using StudySuit.PdfReader.Models;

namespace StudySuit.PdfReader.Services;

public static partial class MarkdownFlowRenderer
{
    /// <summary>
    /// Renders Markdown into a FlowDocument optimized for crisp, high-resolution PDF export:
    /// - Includes charts, mermaid diagrams, pictures, tables, and cards identical to the chat UI.
    /// - Pre-fetches and synchronously embeds remote images and mermaid diagrams.
    /// - Excludes live interactive 3D WebView2 browser controls (replaces with a clean study reference card).
    /// - Formatted with high-contrast paper styling (white background, slate ink, indigo accents).
    /// </summary>
    public static async Task<FlowDocument> RenderToFlowDocumentForExportAsync(
        string markdown,
        bool isDarkTheme = false,
        IEnumerable<WebSourceReference>? sources = null)
    {
        var palette = ThemePalette.For(isDarkTheme);
        var doc = new FlowDocument
        {
            PagePadding = new Thickness(48, 56, 48, 56),
            ColumnWidth = double.PositiveInfinity,
            FontFamily = DefaultAppleFontFamily,
            FontSize = 12.5,
            Foreground = palette.TextBrush,
            Background = isDarkTheme ? palette.CodeBgBrush : Brushes.White,
            TextAlignment = TextAlignment.Left
        };

        if (string.IsNullOrWhiteSpace(markdown))
        {
            return doc;
        }

        string normalized = markdown.Replace("\r\n", "\n").Replace('\r', '\n');
        string[] lines = normalized.Split('\n');

        int i = 0;
        while (i < lines.Length)
        {
            string line = lines[i];
            string trimmed = line.Trim();

            if (string.IsNullOrEmpty(trimmed))
            {
                i++;
                continue;
            }

            // 1. Fenced code / chart / graph / math / mermaid / 3d blocks
            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                string lang = trimmed[3..].Trim().ToLowerInvariant();
                i++;
                var blockLines = new List<string>();
                while (i < lines.Length && !lines[i].TrimStart().StartsWith("```", StringComparison.Ordinal))
                {
                    blockLines.Add(lines[i]);
                    i++;
                }

                if (i < lines.Length)
                {
                    i++; // consume closing ```
                }

                string blockContent = string.Join('\n', blockLines);
                string langClean = (lang ?? "").Trim().ToLowerInvariant();

                if (langClean is "chart" or "charts" or "graph" or "plot" or "barchart" or "bar-chart" or "linechart" or "line-chart" or "piechart" or "pie-chart" or "donut" or "doughnut" or "scatter" or "scatterplot")
                {
                    doc.Blocks.Add(BuildChartBlock(blockContent, palette, isDarkTheme));
                }
                else if (langClean is "mermaid" or "sequence" or "sequencediagram" or "graph-diagram" or "statediagram" or "classdiagram" or "erdiagram" or "gantt" or "gitgraph" ||
                         blockContent.TrimStart().StartsWith("graph ", StringComparison.OrdinalIgnoreCase) ||
                         blockContent.TrimStart().StartsWith("flowchart ", StringComparison.OrdinalIgnoreCase) ||
                         blockContent.TrimStart().StartsWith("sequenceDiagram", StringComparison.OrdinalIgnoreCase) ||
                         blockContent.TrimStart().StartsWith("classDiagram", StringComparison.OrdinalIgnoreCase))
                {
                    var mermaidBlock = await BuildMermaidBlockForExportAsync(blockContent, palette, isDarkTheme).ConfigureAwait(true);
                    doc.Blocks.Add(mermaidBlock);
                }
                else if (langClean is "sketchfab" or "3d" or "3d-model" or "model3d" or "sketchfab-model")
                {
                    // Exclude interactive WebView2 browser process for PDF export; replace with a clean study reference card
                    doc.Blocks.Add(Build3DModelExportCard(blockContent, palette, isDarkTheme));
                }
                else if (langClean is "card" or "cards" or "grid" or "card-grid" or "cards-grid" or "tile" or "tiles")
                {
                    doc.Blocks.Add(BuildCardsBlock(blockContent, palette, isDarkTheme, null));
                }
                else if (langClean is "diagram" or "flow")
                {
                    doc.Blocks.Add(BuildDiagramBlock(blockContent, palette));
                }
                else if (langClean is "metrics" or "kpi" or "stats")
                {
                    doc.Blocks.Add(BuildMetricsBlock(blockContent, palette));
                }
                else if (langClean is "callout" or "alert")
                {
                    doc.Blocks.Add(BuildCalloutJsonBlock(blockContent, palette, isDarkTheme, null));
                }
                else if (langClean is "math" or "latex" or "chem" or "chemistry" or "equation")
                {
                    doc.Blocks.Add(BuildEquationBlock(blockContent, isDarkTheme));
                }
                else if (langClean is "json" or "")
                {
                    if (TryBuildAutoDetectedJsonBlock(blockContent, palette, isDarkTheme, null, out Block? autoBlock))
                    {
                        doc.Blocks.Add(autoBlock!);
                    }
                    else
                    {
                        doc.Blocks.Add(BuildCodeBlock(lang ?? "", blockContent, palette));
                    }
                }
                else
                {
                    doc.Blocks.Add(BuildCodeBlock(lang ?? "", blockContent, palette));
                }

                continue;
            }

            // 2. Display Math Blocks ($$ ... $$ or \[ ... \])
            if (trimmed.StartsWith("$$", StringComparison.Ordinal) ||
                trimmed.StartsWith(@"\[", StringComparison.Ordinal))
            {
                string closeToken = trimmed.StartsWith("$$", StringComparison.Ordinal) ? "$$" : @"\]";
                string openToken = trimmed.StartsWith("$$", StringComparison.Ordinal) ? "$$" : @"\[";

                if (trimmed.Length > openToken.Length + closeToken.Length &&
                    trimmed.EndsWith(closeToken, StringComparison.Ordinal))
                {
                    string formula = trimmed[openToken.Length..^closeToken.Length].Trim();
                    doc.Blocks.Add(BuildEquationBlock(formula, isDarkTheme));
                    i++;
                    continue;
                }

                var mathLines = new List<string>();
                string firstRest = trimmed[openToken.Length..].Trim();
                if (!string.IsNullOrEmpty(firstRest))
                {
                    mathLines.Add(firstRest);
                }

                i++;
                while (i < lines.Length)
                {
                    string cur = lines[i].Trim();
                    if (cur.EndsWith(closeToken, StringComparison.Ordinal))
                    {
                        string beforeClose = cur[..^closeToken.Length].Trim();
                        if (!string.IsNullOrEmpty(beforeClose))
                        {
                            mathLines.Add(beforeClose);
                        }

                        i++;
                        break;
                    }

                    mathLines.Add(lines[i]);
                    i++;
                }

                doc.Blocks.Add(BuildEquationBlock(string.Join(' ', mathLines), isDarkTheme));
                continue;
            }

            // 3. Standalone Image line: ![alt](src)
            var imgMatch = StandaloneImageRegex().Match(trimmed);
            if (imgMatch.Success)
            {
                string rawLine = trimmed;
                string alt = imgMatch.Groups[1].Value;
                string src = imgMatch.Groups[2].Value;

                if (IsSketchfabOr3D(src, alt) || IsSketchfabOr3D(rawLine, alt))
                {
                    doc.Blocks.Add(Build3DModelExportCard(src, palette, isDarkTheme, alt));
                    i++;
                    continue;
                }

                if (rawLine.StartsWith('!') || IsLikelyImageUrl(src))
                {
                    var imgBlock = await BuildImageBlockForExportAsync(alt, src, palette, isDarkTheme).ConfigureAwait(true);
                    doc.Blocks.Add(imgBlock);
                    i++;
                    continue;
                }
            }

            // 3b. Standalone Sketchfab 3D Model URL
            if (trimmed.StartsWith("https://sketchfab.com/", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("http://sketchfab.com/", StringComparison.OrdinalIgnoreCase))
            {
                doc.Blocks.Add(Build3DModelExportCard(trimmed, palette, isDarkTheme));
                i++;
                continue;
            }

            // 4. Horizontal Rule
            if (HorizontalRuleRegex().IsMatch(trimmed))
            {
                doc.Blocks.Add(new BlockUIContainer(new Border
                {
                    Height = 1,
                    Background = palette.BorderBrush,
                    Margin = new Thickness(0, 8, 0, 8)
                }));
                i++;
                continue;
            }

            // 5. Headings (# .. ####)
            var headingMatch = HeadingRegex().Match(trimmed);
            if (headingMatch.Success)
            {
                int level = headingMatch.Groups[1].Value.Length;
                string headingText = headingMatch.Groups[2].Value.Trim();
                var p = new Paragraph
                {
                    FontSize = level switch { 1 => 18, 2 => 15.5, 3 => 14, _ => 13 },
                    FontWeight = FontWeights.SemiBold,
                    Foreground = level switch { 1 => palette.AccentBrush, _ => palette.TextBrush },
                    Margin = new Thickness(0, level == 1 ? 10 : 7, 0, 4)
                };
                AppendInlines(p.Inlines, headingText, palette, isDarkTheme, null);
                doc.Blocks.Add(p);
                i++;
                continue;
            }

            // 6. Markdown Table (| ... | followed by | --- |)
            if (trimmed.StartsWith('|') && i + 1 < lines.Length && TableSeparatorRegex().IsMatch(lines[i + 1].Trim()))
            {
                var tableLines = new List<string> { lines[i] };
                i += 2;
                while (i < lines.Length && lines[i].Trim().StartsWith('|'))
                {
                    tableLines.Add(lines[i]);
                    i++;
                }

                doc.Blocks.Add(BuildTableBlock(tableLines, palette, isDarkTheme, null));
                continue;
            }

            // 7. Blockquote (> ...)
            if (trimmed.StartsWith('>'))
            {
                var quoteLines = new List<string>();
                while (i < lines.Length && lines[i].TrimStart().StartsWith('>'))
                {
                    quoteLines.Add(lines[i].TrimStart()[1..].TrimStart());
                    i++;
                }

                string joinedQuote = string.Join("\n", quoteLines).Trim();
                var alertMatch = CalloutHeaderRegex().Match(joinedQuote);
                if (alertMatch.Success)
                {
                    string kind = alertMatch.Groups[1].Value.ToUpperInvariant();
                    string body = joinedQuote[alertMatch.Length..].Trim();
                    doc.Blocks.Add(BuildAlertCard(kind, kind, body, palette, isDarkTheme, null));
                    continue;
                }

                var quotePara = new Paragraph
                {
                    Margin = new Thickness(0, 4, 0, 6),
                    Padding = new Thickness(10, 6, 8, 6),
                    BorderThickness = new Thickness(3, 0, 0, 0),
                    BorderBrush = palette.AccentBrush,
                    Background = palette.SubtleSurfaceBrush,
                    Foreground = palette.MutedBrush
                };
                AppendInlines(quotePara.Inlines, string.Join(" ", quoteLines), palette, isDarkTheme, null);
                doc.Blocks.Add(quotePara);
                continue;
            }

            // 8. Bullet or Numbered List
            if (BulletItemRegex().IsMatch(trimmed) || NumberedItemRegex().IsMatch(trimmed))
            {
                bool isOrdered = NumberedItemRegex().IsMatch(trimmed);
                var list = new List
                {
                    MarkerStyle = isOrdered ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc,
                    Margin = new Thickness(0, 3, 0, 6),
                    Padding = new Thickness(18, 0, 0, 0)
                };

                while (i < lines.Length)
                {
                    string curTrim = lines[i].Trim();
                    Match m = isOrdered ? NumberedItemRegex().Match(curTrim) : BulletItemRegex().Match(curTrim);
                    if (!m.Success)
                    {
                        break;
                    }

                    var itemPara = new Paragraph { Margin = new Thickness(0, 1.5, 0, 2) };
                    AppendInlines(itemPara.Inlines, m.Groups[1].Value.Trim(), palette, isDarkTheme, null);
                    list.ListItems.Add(new ListItem(itemPara));
                    i++;
                }

                doc.Blocks.Add(list);
                continue;
            }

            // 9. Standard Paragraph
            var paraLines = new List<string>();
            while (i < lines.Length)
            {
                string curTrim = lines[i].Trim();
                if (string.IsNullOrEmpty(curTrim) ||
                    curTrim.StartsWith("```", StringComparison.Ordinal) ||
                    curTrim.StartsWith("$$", StringComparison.Ordinal) ||
                    curTrim.StartsWith(@"\[", StringComparison.Ordinal) ||
                    curTrim.StartsWith('>') ||
                    HeadingRegex().IsMatch(curTrim) ||
                    BulletItemRegex().IsMatch(curTrim) ||
                    NumberedItemRegex().IsMatch(curTrim) ||
                    HorizontalRuleRegex().IsMatch(curTrim) ||
                    StandaloneImageRegex().IsMatch(curTrim) ||
                    (curTrim.StartsWith('|') && i + 1 < lines.Length && TableSeparatorRegex().IsMatch(lines[i + 1].Trim())))
                {
                    break;
                }

                paraLines.Add(curTrim);
                i++;
            }

            if (paraLines.Count > 0)
            {
                var p = new Paragraph { Margin = new Thickness(0, 0, 0, 7) };
                AppendInlines(p.Inlines, string.Join(" ", paraLines), palette, isDarkTheme, null);
                doc.Blocks.Add(p);
            }
        }

        // 10. Append Sources & References section if provided
        if (sources != null && sources.Any())
        {
            doc.Blocks.Add(BuildSourcesExportBlock(sources, palette, isDarkTheme));
        }

        return doc;
    }

    private static async Task<Block> BuildMermaidBlockForExportAsync(string code, ThemePalette palette, bool isDarkTheme)
    {
        string cleanCode = code.Trim();
        if (string.IsNullOrWhiteSpace(cleanCode))
        {
            return BuildCodeBlock("mermaid", code, palette);
        }

        try
        {
            string firstLine = cleanCode.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
            string typeBadge = "Flowchart";
            if (firstLine.StartsWith("sequence", StringComparison.OrdinalIgnoreCase)) typeBadge = "Sequence Diagram";
            else if (firstLine.StartsWith("class", StringComparison.OrdinalIgnoreCase)) typeBadge = "Class Diagram";
            else if (firstLine.StartsWith("state", StringComparison.OrdinalIgnoreCase)) typeBadge = "State Diagram";
            else if (firstLine.StartsWith("erDiagram", StringComparison.OrdinalIgnoreCase)) typeBadge = "ER Diagram";
            else if (firstLine.StartsWith("gantt", StringComparison.OrdinalIgnoreCase)) typeBadge = "Gantt Chart";
            else if (firstLine.StartsWith("gitGraph", StringComparison.OrdinalIgnoreCase)) typeBadge = "Git Graph";
            else if (firstLine.StartsWith("mindmap", StringComparison.OrdinalIgnoreCase)) typeBadge = "Mindmap";
            else if (firstLine.StartsWith("pie", StringComparison.OrdinalIgnoreCase)) typeBadge = "Pie Chart";

            var payloadObj = new
            {
                code = cleanCode,
                mermaid = new
                {
                    theme = isDarkTheme ? "dark" : "default"
                }
            };
            string jsonPayload = JsonSerializer.Serialize(payloadObj);
            byte[] bytes = Encoding.UTF8.GetBytes(jsonPayload);
            string base64 = Convert.ToBase64String(bytes);
            string imageUrl = $"https://mermaid.ink/img/{base64}";

            byte[]? imgBytes = await TryFetchImageBytesAsync(imageUrl).ConfigureAwait(true);
            if (imgBytes != null && imgBytes.Length > 0)
            {
                var bmp = LoadBitmapFromBytes(imgBytes);

                var outerBorder = new Border
                {
                    Background = palette.CardBackgroundBrush,
                    BorderBrush = palette.BorderBrush,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(10),
                    Margin = new Thickness(0, 8, 0, 10),
                    Padding = new Thickness(12)
                };

                var stack = new StackPanel();

                var headerDock = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };

                var badgeBorder = new Border
                {
                    Background = isDarkTheme
                        ? new SolidColorBrush(Color.FromArgb(40, 56, 189, 248))
                        : new SolidColorBrush(Color.FromArgb(25, 14, 165, 233)),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(6, 2, 6, 2),
                    Child = new TextBlock
                    {
                        Text = typeBadge,
                        FontSize = 10,
                        FontWeight = FontWeights.Medium,
                        Foreground = new SolidColorBrush(Color.FromRgb(2, 132, 199))
                    }
                };
                DockPanel.SetDock(badgeBorder, Dock.Right);
                headerDock.Children.Add(badgeBorder);

                var titleStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                titleStack.Children.Add(new Wpf.Ui.Controls.SymbolIcon
                {
                    Symbol = Wpf.Ui.Controls.SymbolRegular.BranchFork24,
                    FontSize = 14,
                    Foreground = new SolidColorBrush(Color.FromRgb(56, 189, 248)),
                    Margin = new Thickness(0, 0, 6, 0),
                    VerticalAlignment = VerticalAlignment.Center
                });
                titleStack.Children.Add(new TextBlock
                {
                    Text = "Mermaid Visual Diagram",
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = palette.TextBrush,
                    VerticalAlignment = VerticalAlignment.Center
                });
                headerDock.Children.Add(titleStack);
                stack.Children.Add(headerDock);

                var imgBorder = new Border
                {
                    CornerRadius = new CornerRadius(6),
                    Background = isDarkTheme ? new SolidColorBrush(Color.FromArgb(50, 15, 23, 42)) : Brushes.White,
                    BorderBrush = palette.BorderBrush,
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(8),
                    ClipToBounds = true
                };

                var img = new Image
                {
                    Source = bmp,
                    MaxWidth = 620,
                    Stretch = Stretch.Uniform,
                    HorizontalAlignment = HorizontalAlignment.Center
                };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                imgBorder.Child = img;
                stack.Children.Add(imgBorder);

                outerBorder.Child = stack;
                return new BlockUIContainer(outerBorder);
            }
        }
        catch { }

        // Fallback: render formatted code block if offline or fetch failed
        return BuildCodeBlock("mermaid", code, palette);
    }

    private static async Task<Block> BuildImageBlockForExportAsync(string alt, string source, ThemePalette palette, bool isDarkTheme)
    {
        try
        {
            byte[]? imgBytes = null;
            string trimmed = source.Trim();
            if (trimmed.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
            {
                int comma = trimmed.IndexOf(',');
                if (comma > 0)
                {
                    imgBytes = Convert.FromBase64String(trimmed[(comma + 1)..]);
                }
            }
            else if (File.Exists(trimmed))
            {
                imgBytes = await File.ReadAllBytesAsync(trimmed).ConfigureAwait(true);
            }
            else if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                     trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                imgBytes = await TryFetchImageBytesAsync(trimmed).ConfigureAwait(true);
                if (imgBytes == null && FallbackImageResolver != null)
                {
                    string searchTopic = !string.IsNullOrWhiteSpace(alt) ? ExtractSearchKeywords(alt) : ExtractKeywordsFromUrl(trimmed);
                    if (!string.IsNullOrWhiteSpace(searchTopic))
                    {
                        string? fallbackUrl = await FallbackImageResolver(searchTopic).ConfigureAwait(true);
                        if (!string.IsNullOrWhiteSpace(fallbackUrl))
                        {
                            imgBytes = await TryFetchImageBytesAsync(fallbackUrl).ConfigureAwait(true);
                        }
                    }
                }
            }

            if (imgBytes != null && imgBytes.Length > 0)
            {
                var bmp = LoadBitmapFromBytes(imgBytes);
                var outerBorder = new Border
                {
                    CornerRadius = new CornerRadius(8),
                    BorderThickness = new Thickness(1),
                    BorderBrush = palette.BorderBrush,
                    Background = palette.SubtleSurfaceBrush,
                    Padding = new Thickness(6),
                    Margin = new Thickness(0, 6, 0, 8),
                    ClipToBounds = true
                };

                var stack = new StackPanel();
                var img = new Image
                {
                    Source = bmp,
                    MaxWidth = 520,
                    Stretch = Stretch.Uniform,
                    HorizontalAlignment = HorizontalAlignment.Center
                };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                stack.Children.Add(img);

                if (!string.IsNullOrWhiteSpace(alt))
                {
                    stack.Children.Add(new TextBlock
                    {
                        Text = alt,
                        FontSize = 10.5,
                        Foreground = palette.MutedBrush,
                        Margin = new Thickness(4, 4, 4, 2),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        TextWrapping = TextWrapping.Wrap
                    });
                }

                outerBorder.Child = stack;
                return new BlockUIContainer(outerBorder);
            }
        }
        catch { }

        if (!string.IsNullOrWhiteSpace(alt))
        {
            return new Paragraph(new Run($"📷 Visual Reference: {alt}"))
            {
                FontSize = 11,
                Foreground = palette.MutedBrush,
                FontStyle = FontStyles.Italic,
                Margin = new Thickness(0, 2, 0, 4)
            };
        }
        return new Paragraph();
    }

    private static Block Build3DModelExportCard(string spec, ThemePalette palette, bool isDarkTheme, string? customTitle = null)
    {
        string raw = spec.Trim();
        string title = !string.IsNullOrWhiteSpace(customTitle) ? customTitle : "Interactive 3D Model";

        if (TryFlexibleParseJson(raw, out var doc))
        {
            using (doc)
            {
                var root = doc.RootElement;
                if (string.IsNullOrWhiteSpace(customTitle))
                {
                    if (root.TryGetProperty("title", out var tp)) title = tp.GetString() ?? title;
                    else if (root.TryGetProperty("name", out var np)) title = np.GetString() ?? title;
                }
            }
        }

        var border = new Border
        {
            Background = palette.CardBackgroundBrush,
            BorderBrush = palette.BorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Margin = new Thickness(0, 6, 0, 8),
            Padding = new Thickness(12, 8, 12, 8)
        };

        var dock = new DockPanel();
        var icon = new Wpf.Ui.Controls.SymbolIcon
        {
            Symbol = Wpf.Ui.Controls.SymbolRegular.Cube24,
            FontSize = 18,
            Foreground = new SolidColorBrush(Color.FromRgb(99, 102, 241)),
            Margin = new Thickness(0, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        DockPanel.SetDock(icon, Dock.Left);
        dock.Children.Add(icon);

        var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        textStack.Children.Add(new TextBlock
        {
            Text = $"3D Model: {title}",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = palette.TextBrush
        });
        textStack.Children.Add(new TextBlock
        {
            Text = "Interactive 3D model can be explored directly in the InkWeaver Assistant viewer",
            FontSize = 10,
            Foreground = palette.SecondaryTextBrush,
            Margin = new Thickness(0, 2, 0, 0)
        });
        dock.Children.Add(textStack);

        border.Child = dock;
        return new BlockUIContainer(border);
    }

    private static Block BuildSourcesExportBlock(IEnumerable<WebSourceReference> sources, ThemePalette palette, bool isDarkTheme)
    {
        var border = new Border
        {
            Background = palette.CardBackgroundBrush,
            BorderBrush = palette.BorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Margin = new Thickness(0, 14, 0, 8),
            Padding = new Thickness(14, 10, 14, 10)
        };

        var stack = new StackPanel();
        var headerDock = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };

        var icon = new Wpf.Ui.Controls.SymbolIcon
        {
            Symbol = Wpf.Ui.Controls.SymbolRegular.Link24,
            FontSize = 13,
            Foreground = new SolidColorBrush(Color.FromRgb(56, 189, 248)),
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        DockPanel.SetDock(icon, Dock.Left);
        headerDock.Children.Add(icon);

        var title = new TextBlock
        {
            Text = "Sources & References",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = palette.TextBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        headerDock.Children.Add(title);
        stack.Children.Add(headerDock);

        foreach (var src in sources)
        {
            var itemDock = new DockPanel { Margin = new Thickness(0, 2, 0, 4) };
            var numBlock = new TextBlock
            {
                Text = $"[{src.Index}]",
                FontSize = 11,
                FontWeight = FontWeights.Bold,
                Foreground = palette.AccentBrush,
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Top
            };
            DockPanel.SetDock(numBlock, Dock.Left);
            itemDock.Children.Add(numBlock);

            var textStack = new StackPanel();
            textStack.Children.Add(new TextBlock
            {
                Text = src.Title,
                FontSize = 11,
                FontWeight = FontWeights.Medium,
                Foreground = palette.TextBrush,
                TextWrapping = TextWrapping.Wrap
            });
            if (!string.IsNullOrWhiteSpace(src.Url))
            {
                textStack.Children.Add(new TextBlock
                {
                    Text = src.Url,
                    FontSize = 9.5,
                    Foreground = palette.SecondaryTextBrush,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Margin = new Thickness(0, 1, 0, 0)
                });
            }
            itemDock.Children.Add(textStack);
            stack.Children.Add(itemDock);
        }

        border.Child = stack;
        return new BlockUIContainer(border);
    }
}
