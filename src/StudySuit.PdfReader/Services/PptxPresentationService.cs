using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Media.Imaging;
using System.Xml.Linq;
using SkiaSharp;
using StudySuit.PdfReader.Models;

namespace StudySuit.PdfReader.Services;

/// <summary>
/// Renders PowerPoint presentations (.pptx/.ppsx/.potx/.pptm, plus .ppt via PowerPoint/LibreOffice or binary text fallback)
/// strictly in read-only mode using managed OpenXML parsing and SkiaSharp.
/// </summary>
public sealed class PptxPresentationService
{
    private const double EmusPerPoint = 12700.0; // 914400 EMUs/inch / 72 pt/inch

    private static readonly XNamespace NsP = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private static readonly XNamespace NsA = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace NsR = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace NsRel = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace NsMc = "http://schemas.openxmlformats.org/markup-compatibility/2006";

    private static readonly HashSet<string> SupportedPresentationExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pptx", ".ppt", ".ppsx", ".potx", ".pptm"
    };

    private static readonly string PptCacheRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "StudySuit",
        "PptCache");

    private readonly ConcurrentDictionary<string, CachedPresentation> _cache = new(StringComparer.OrdinalIgnoreCase);

    public static bool IsPresentationFile(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return false;
        string ext = Path.GetExtension(filePath);
        return SupportedPresentationExtensions.Contains(ext);
    }

    public async Task<PdfDocumentInfo> OpenPresentationAsync(string filePath, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(filePath))
        {
            throw new FileNotFoundException("Presentation file not found.", filePath);
        }

        CachedPresentation deck = await GetOrLoadPresentationAsync(filePath, cancellationToken).ConfigureAwait(false);

        return new PdfDocumentInfo
        {
            FilePath = filePath,
            FileName = Path.GetFileName(filePath),
            Title = deck.Title,
            Author = deck.Author,
            Subject = deck.Slides.Count > 0 ? $"{deck.Slides.Count} slides (Read-Only)" : "Presentation (Read-Only)",
            Creator = deck.Creator,
            Producer = "InkWeaver Read-Only Slide Engine",
            PdfVersion = deck.FormatBadge,
            CreationDate = string.Empty,
            FileSizeBytes = new FileInfo(filePath).Length,
            PageCount = deck.Slides.Count,
            PageSizes = deck.Slides.Select(_ => deck.SlideSize).ToList(),
            Bookmarks = deck.Bookmarks,
            IsReadOnly = true,
            FormatBadge = deck.FormatBadge
        };
    }

    public async Task<BitmapSource> RenderSlideAsync(
        string filePath,
        int slideNumber,
        int dpi,
        int rotationDegrees,
        bool invertColors = false,
        CancellationToken cancellationToken = default)
    {
        CachedPresentation deck = await GetOrLoadPresentationAsync(filePath, cancellationToken).ConfigureAwait(false);
        if (slideNumber < 1 || slideNumber > deck.Slides.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(slideNumber), "Slide number out of range.");
        }

        int clampedDpi = Math.Clamp(dpi, 24, 300);
        double scale = clampedDpi / 72.0;
        int baseWidth = Math.Max(64, (int)Math.Round(deck.SlideSize.WidthPoints * scale));
        int baseHeight = Math.Max(64, (int)Math.Round(deck.SlideSize.HeightPoints * scale));

        SlideData slide = deck.Slides[slideNumber - 1];

        return await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            using var baseBitmap = new SKBitmap(baseWidth, baseHeight, SKColorType.Bgra8888, SKAlphaType.Premul);
            using (var canvas = new SKCanvas(baseBitmap))
            {
                RenderSlideToCanvas(canvas, baseWidth, baseHeight, scale, deck, slide);
            }

            using SKBitmap finalBitmap = ApplyRotationIfNeeded(baseBitmap, rotationDegrees);
            return PdfService.ConvertToFrozenBitmapSource(finalBitmap, invertColors);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<PdfWordBox>> GetSlideWordsAsync(
        string filePath,
        int slideNumber,
        CancellationToken cancellationToken = default)
    {
        CachedPresentation deck = await GetOrLoadPresentationAsync(filePath, cancellationToken).ConfigureAwait(false);
        if (slideNumber < 1 || slideNumber > deck.Slides.Count)
        {
            return [];
        }

        return deck.Slides[slideNumber - 1].Words;
    }

    public async Task<string> GetSlideTextAsync(
        string filePath,
        int slideNumber,
        CancellationToken cancellationToken = default)
    {
        CachedPresentation deck = await GetOrLoadPresentationAsync(filePath, cancellationToken).ConfigureAwait(false);
        if (slideNumber < 1 || slideNumber > deck.Slides.Count)
        {
            return string.Empty;
        }

        return deck.Slides[slideNumber - 1].PlainText;
    }

    public async Task<IReadOnlyList<SearchMatch>> SearchAsync(
        string filePath,
        string query,
        bool caseSensitive = false,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        CachedPresentation deck = await GetOrLoadPresentationAsync(filePath, cancellationToken).ConfigureAwait(false);
        string trimmed = query.Trim();

        return await Task.Run<IReadOnlyList<SearchMatch>>(() =>
        {
            var results = new List<SearchMatch>();
            int matchIdx = 0;

            foreach (SlideData slide in deck.Slides)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (slide.Words.Count == 0) continue;

                foreach (var hit in PdfService.FindWordMatches(slide.Words, trimmed, caseSensitive))
                {
                    results.Add(new SearchMatch
                    {
                        MatchIndex = matchIdx++,
                        PageNumber = slide.SlideNumber,
                        Snippet = hit.Snippet,
                        Rects = hit.Rects
                    });
                }
            }

            return results;
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<CachedPresentation> GetOrLoadPresentationAsync(string filePath, CancellationToken ct)
    {
        DateTime lastWriteUtc = File.GetLastWriteTimeUtc(filePath);
        if (_cache.TryGetValue(filePath, out var existing) && existing.LastWriteUtc == lastWriteUtc)
        {
            return existing;
        }

        CachedPresentation loaded = await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            string ext = Path.GetExtension(filePath);

            if (string.Equals(ext, ".ppt", StringComparison.OrdinalIgnoreCase))
            {
                // Try converting legacy .ppt to cached .pptx via installed PowerPoint or LibreOffice
                string? convertedPptx = TryConvertLegacyPptToPptx(filePath, lastWriteUtc);
                if (!string.IsNullOrEmpty(convertedPptx) && File.Exists(convertedPptx))
                {
                    return ParseOpenXmlPptx(filePath, convertedPptx, lastWriteUtc, "PPT • Read-Only");
                }

                // Pure managed fallback for legacy binary .ppt when Office/LibreOffice is unavailable
                return BuildLegacyBinaryFallbackPresentation(filePath, lastWriteUtc);
            }

            return ParseOpenXmlPptx(filePath, filePath, lastWriteUtc, "PPTX • Read-Only");
        }, ct).ConfigureAwait(false);

        _cache[filePath] = loaded;
        return loaded;
    }

    private static CachedPresentation ParseOpenXmlPptx(
        string originalPath,
        string archivePath,
        DateTime lastWriteUtc,
        string formatBadge)
    {
        using var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);

        // Read package core metadata if present
        (string docTitle, string docAuthor, string docCreator) = ReadCoreProperties(zip);

        // Read theme colors and fonts
        var theme = ReadTheme(zip);

        // Read presentation.xml
        XDocument? presDoc = ReadXmlEntry(zip, "ppt/presentation.xml");
        if (presDoc?.Root is null)
        {
            throw new InvalidDataException("Invalid PowerPoint archive: missing ppt/presentation.xml.");
        }

        var presRels = ReadRels(zip, "ppt/_rels/presentation.xml.rels");

        // Determine slide dimensions (default 16:9 13.333" x 7.5" = 960 x 540 pt if unspecified)
        double widthPt = 960.0;
        double heightPt = 540.0;
        XElement? sldSz = presDoc.Root.Element(NsP + "sldSz");
        if (sldSz is not null)
        {
            long cx = ParseLongAttr(sldSz, "cx", 12192000L);
            long cy = ParseLongAttr(sldSz, "cy", 6858000L);
            widthPt = Math.Max(200.0, cx / EmusPerPoint);
            heightPt = Math.Max(150.0, cy / EmusPerPoint);
        }

        var slideSize = new PdfPageSize(widthPt, heightPt);
        var slideEntries = new List<string>();

        XElement? sldIdLst = presDoc.Root.Element(NsP + "sldIdLst");
        if (sldIdLst is not null)
        {
            foreach (XElement sldId in sldIdLst.Elements(NsP + "sldId"))
            {
                string? relId = sldId.Attribute(NsR + "id")?.Value;
                if (!string.IsNullOrWhiteSpace(relId) && presRels.TryGetValue(relId, out string? target))
                {
                    slideEntries.Add(ResolvePackagePath("ppt/presentation.xml", target));
                }
            }
        }

        // Fallback if presentation.xml lacked ordered sldIdLst targets
        if (slideEntries.Count == 0)
        {
            slideEntries.AddRange(zip.Entries
                .Select(e => NormalizeZipPath(e.FullName))
                .Where(n => n.StartsWith("ppt/slides/slide", StringComparison.OrdinalIgnoreCase) && n.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                .OrderBy(ExtractTrailingNumber)
                .ThenBy(n => n, StringComparer.OrdinalIgnoreCase));
        }

        // Cache parsed masters and layouts + media bytes
        var masterCache = new Dictionary<string, SlideLayer>(StringComparer.OrdinalIgnoreCase);
        var layoutCache = new Dictionary<string, SlideLayer>(StringComparer.OrdinalIgnoreCase);
        var mediaCache = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

        var slides = new List<SlideData>(slideEntries.Count);
        var bookmarks = new List<PdfBookmarkItem>(slideEntries.Count);

        for (int i = 0; i < slideEntries.Count; i++)
        {
            int slideNum = i + 1;
            string slidePath = slideEntries[i];
            XDocument? sldDoc = ReadXmlEntry(zip, slidePath);
            if (sldDoc?.Root is null) continue;

            var sldRels = ReadRels(zip, ToRelsPath(slidePath));

            // Resolve SlideLayout -> SlideMaster hierarchy
            SlideLayer? layoutLayer = null;
            SlideLayer? masterLayer = null;
            ThemePalette masterTheme = theme;
            ThemePalette layoutTheme = theme;
            bool layoutShowMasterSp = true;
            string? layoutPath = FindRelTargetByTypeFragment(sldRels, zip, slidePath, "slideLayout");
            if (layoutPath is null)
            {
                layoutPath = FindAnyRelTargetEndingWith(sldRels, slidePath, "slideLayouts/");
            }

            if (!string.IsNullOrWhiteSpace(layoutPath))
            {
                if (!layoutCache.TryGetValue(layoutPath, out layoutLayer))
                {
                    var lRels = ReadRels(zip, ToRelsPath(layoutPath));
                    string? masterPath = FindAnyRelTargetEndingWith(lRels, layoutPath, "slideMasters/");
                    if (!string.IsNullOrWhiteSpace(masterPath) && !masterCache.TryGetValue(masterPath, out masterLayer))
                    {
                        var mRels = ReadRels(zip, ToRelsPath(masterPath));
                        XDocument? mDoc = ReadXmlEntry(zip, masterPath);
                        if (mDoc?.Root is not null)
                        {
                            masterTheme = theme.ApplyLayerColorMap(mDoc.Root);
                            masterLayer = ParseLayer(mDoc.Root, masterPath, mRels, zip, masterTheme, mediaCache, null);
                            masterCache[masterPath] = masterLayer;
                        }
                    }
                    else if (!string.IsNullOrWhiteSpace(masterPath) && masterCache.TryGetValue(masterPath, out masterLayer))
                    {
                        masterTheme = masterLayer.EffectiveTheme;
                    }

                    XDocument? lDoc = ReadXmlEntry(zip, layoutPath);
                    if (lDoc?.Root is not null)
                    {
                        layoutTheme = masterTheme.ApplyLayerColorMap(lDoc.Root);
                        layoutLayer = ParseLayer(lDoc.Root, layoutPath, lRels, zip, layoutTheme, mediaCache, masterLayer);
                        layoutCache[layoutPath] = layoutLayer;
                    }
                }
                else
                {
                    layoutTheme = layoutLayer.EffectiveTheme;
                    var lRels = ReadRels(zip, ToRelsPath(layoutPath));
                    string? masterPath = FindAnyRelTargetEndingWith(lRels, layoutPath, "slideMasters/");
                    if (!string.IsNullOrWhiteSpace(masterPath) && masterCache.TryGetValue(masterPath, out masterLayer))
                    {
                        masterTheme = masterLayer.EffectiveTheme;
                    }
                }

                if (layoutLayer is not null)
                {
                    layoutShowMasterSp = layoutLayer.ShowMasterShapes;
                }
            }

            ThemePalette slideTheme = layoutTheme.ApplyLayerColorMap(sldDoc.Root);
            SlideLayer slideLayer = ParseLayer(sldDoc.Root, slidePath, sldRels, zip, slideTheme, mediaCache, layoutLayer);

            // Resolve effective background cascade: slide -> layout -> master -> crisp white
            BackgroundSpec effectiveBg = slideLayer.Background
                ?? layoutLayer?.Background
                ?? masterLayer?.Background
                ?? new BackgroundSpec { SolidColor = SKColors.White };

            // Compose drawables respecting showMasterSp="0" on layout or slide
            var items = new List<SlideDrawable>();
            if (masterLayer is not null && layoutShowMasterSp && slideLayer.ShowMasterShapes)
            {
                items.AddRange(masterLayer.Drawables.Where(d => !d.IsPlaceholder));
            }
            if (layoutLayer is not null)
            {
                items.AddRange(layoutLayer.Drawables.Where(d => !d.IsPlaceholder));
            }
            items.AddRange(slideLayer.Drawables);

            // Collect slide title and searchable words
            string? slideTitle = FindSlideTitle(slideLayer);
            var words = new List<PdfWordBox>();
            var plainSb = new StringBuilder();
            CollectWordsFromDrawables(items, widthPt, heightPt, words, plainSb);

            slides.Add(new SlideData
            {
                SlideNumber = slideNum,
                Title = string.IsNullOrWhiteSpace(slideTitle) ? $"Slide {slideNum}" : slideTitle,
                Background = effectiveBg,
                Drawables = items,
                Words = words,
                PlainText = plainSb.ToString().Trim()
            });

            bookmarks.Add(new PdfBookmarkItem
            {
                Title = string.IsNullOrWhiteSpace(slideTitle) ? $"Slide {slideNum}" : $"{slideNum}. {slideTitle}",
                PageNumber = slideNum
            });
        }

        if (slides.Count == 0)
        {
            throw new InvalidDataException("This PowerPoint presentation contains no readable slides.");
        }

        return new CachedPresentation
        {
            FilePath = originalPath,
            LastWriteUtc = lastWriteUtc,
            Title = string.IsNullOrWhiteSpace(docTitle) ? Path.GetFileNameWithoutExtension(originalPath) : docTitle,
            Author = docAuthor,
            Creator = docCreator,
            FormatBadge = formatBadge,
            SlideSize = slideSize,
            Slides = slides,
            Bookmarks = bookmarks,
            Theme = theme,
            MediaCache = mediaCache
        };
    }

    private static SlideLayer ParseLayer(
        XElement root,
        string partPath,
        Dictionary<string, string> rels,
        ZipArchive zip,
        ThemePalette theme,
        Dictionary<string, byte[]> mediaCache,
        SlideLayer? parentLayer)
    {
        bool showMasterShapes = !string.Equals(root.Attribute("showMasterSp")?.Value, "0", StringComparison.Ordinal);
        XElement? cSld = root.Element(NsP + "cSld");
        if (cSld is null)
        {
            return new SlideLayer { EffectiveTheme = theme, ShowMasterShapes = showMasterShapes };
        }

        BackgroundSpec? bg = ParseBackground(cSld.Element(NsP + "bg"), partPath, rels, zip, theme, mediaCache);
        var drawables = new List<SlideDrawable>();
        var placeholders = new List<PlaceholderSlot>();

        XElement? spTree = cSld.Element(NsP + "spTree");
        if (spTree is not null)
        {
            ParseShapeTree(spTree, partPath, rels, zip, theme, mediaCache, parentLayer, drawables, placeholders, 0, 0, 1, 1);
        }

        return new SlideLayer
        {
            EffectiveTheme = theme,
            ShowMasterShapes = showMasterShapes,
            Background = bg,
            Drawables = drawables,
            Placeholders = placeholders
        };
    }

    private static void ParseShapeTree(
        XElement container,
        string partPath,
        Dictionary<string, string> rels,
        ZipArchive zip,
        ThemePalette theme,
        Dictionary<string, byte[]> mediaCache,
        SlideLayer? parentLayer,
        List<SlideDrawable> drawables,
        List<PlaceholderSlot> placeholders,
        double offsetXPt,
        double offsetYPt,
        double groupScaleX,
        double groupScaleY)
    {
        foreach (XElement el in container.Elements())
        {
            if (el.Name == NsMc + "AlternateContent")
            {
                XElement? branch = el.Element(NsMc + "Fallback") ?? el.Element(NsMc + "Choice");
                if (branch is not null)
                {
                    ParseShapeTree(branch, partPath, rels, zip, theme, mediaCache, parentLayer, drawables, placeholders, offsetXPt, offsetYPt, groupScaleX, groupScaleY);
                }
                continue;
            }

            if (el.Name == NsP + "sp" || el.Name == NsP + "cxnSp")
            {
                bool isConnector = el.Name == NsP + "cxnSp";
                XElement? nvPr = isConnector
                    ? el.Element(NsP + "nvCxnSpPr")?.Element(NsP + "nvPr")
                    : el.Element(NsP + "nvSpPr")?.Element(NsP + "nvPr");
                XElement? phEl = nvPr?.Element(NsP + "ph");
                bool isPlaceholder = phEl is not null;
                string? phType = phEl?.Attribute("type")?.Value;
                string? phIdx = phEl?.Attribute("idx")?.Value;

                // Filter date/footer/slideNum master placeholders unless populated cleanly
                bool isChromePlaceholder = isPlaceholder &&
                    (string.Equals(phType, "dt", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(phType, "ftr", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(phType, "sldNum", StringComparison.OrdinalIgnoreCase));

                XElement? spPr = el.Element(NsP + "spPr");
                TransformBox? xfrm = ParseTransform(spPr?.Element(NsA + "xfrm"));

                // Inherit layout/master bounds when omitted on the slide placeholder
                PlaceholderSlot? parentPh = isPlaceholder ? parentLayer?.FindPlaceholder(phType, phIdx) : null;
                if (xfrm is null && parentPh?.Transform is not null)
                {
                    xfrm = parentPh.Transform;
                }

                // Store placeholder geometry for children layers (Master -> Layout -> Slide)
                if (isPlaceholder && xfrm is not null)
                {
                    placeholders.Add(new PlaceholderSlot
                    {
                        Type = phType,
                        Idx = phIdx,
                        Transform = xfrm,
                        DefaultFontSizePt = InferPlaceholderFontSize(phType)
                    });
                }

                if (xfrm is null || isChromePlaceholder) continue;

                double xPt = offsetXPt + xfrm.XPt * groupScaleX;
                double yPt = offsetYPt + xfrm.YPt * groupScaleY;
                double wPt = xfrm.WPt * groupScaleX;
                double hPt = xfrm.HPt * groupScaleY;
                if (wPt <= 0.5 && hPt <= 0.5) continue;

                string geom = spPr?.Element(NsA + "prstGeom")?.Attribute("prst")?.Value
                    ?? (isConnector ? "line" : "rect");

                bool explicitNoFill = spPr?.Element(NsA + "noFill") is not null;
                bool explicitNoLine = spPr?.Element(NsA + "ln")?.Element(NsA + "noFill") is not null;
                FillSpec? fill = ParseFill(spPr, partPath, rels, zip, theme, mediaCache);
                StrokeSpec? stroke = ParseStroke(spPr?.Element(NsA + "ln"), theme);

                // Support p:style fillRef / lnRef if explicit spPr omitted stroke/fill and did not mark noFill
                XElement? styleEl = el.Element(NsP + "style");
                if (fill is null && !explicitNoFill && styleEl?.Element(NsA + "fillRef") is { } fillRef)
                {
                    int fillIdx = ParseIntAttr(fillRef, "idx", 0);
                    if (fillIdx > 0 && !isConnector)
                    {
                        SKColor? refClr = ParseFirstColor(fillRef, theme);
                        if (refClr.HasValue && refClr.Value.Alpha > 0)
                        {
                            fill = new FillSpec { SolidColor = refClr.Value };
                        }
                    }
                }
                if (stroke is null && !explicitNoLine && styleEl?.Element(NsA + "lnRef") is { } lnRef)
                {
                    int lnIdx = ParseIntAttr(lnRef, "idx", 0);
                    if (lnIdx > 0)
                    {
                        SKColor? refClr = ParseFirstColor(lnRef, theme);
                        if (refClr.HasValue && refClr.Value.Alpha > 0)
                        {
                            stroke = new StrokeSpec { Color = refClr.Value, WidthPt = Math.Max(0.75, lnIdx * 0.75) };
                        }
                    }
                }

                List<TextParagraphSpec> paragraphs = ParseTextBody(
                    el.Element(NsP + "txBody"),
                    theme,
                    phType,
                    styleEl,
                    out string verticalAnchor,
                    out var bodyInsets);

                // Skip empty decorative placeholder prompt boxes left over from master/layout
                bool hasVisibleShape = fill is not null || stroke is not null;
                bool hasText = paragraphs.Any(p => p.Runs.Any(r => !string.IsNullOrWhiteSpace(r.Text)));
                if (!hasVisibleShape && !hasText) continue;

                drawables.Add(new ShapeDrawable
                {
                    IsPlaceholder = isPlaceholder,
                    PlaceholderType = phType,
                    XPt = xPt,
                    YPt = yPt,
                    WPt = wPt,
                    HPt = hPt,
                    RotationDeg = xfrm.RotationDeg,
                    FlipH = xfrm.FlipH,
                    FlipV = xfrm.FlipV,
                    Geometry = geom,
                    Fill = fill,
                    Stroke = stroke,
                    Paragraphs = paragraphs,
                    VerticalAnchor = verticalAnchor,
                    PadLeft = bodyInsets.Left,
                    PadTop = bodyInsets.Top,
                    PadRight = bodyInsets.Right,
                    PadBottom = bodyInsets.Bottom
                });
            }
            else if (el.Name == NsP + "pic")
            {
                XElement? spPr = el.Element(NsP + "spPr");
                TransformBox? xfrm = ParseTransform(spPr?.Element(NsA + "xfrm"));
                XElement? phEl = el.Element(NsP + "nvPicPr")?.Element(NsP + "nvPr")?.Element(NsP + "ph");
                if (xfrm is null && phEl is not null)
                {
                    xfrm = parentLayer?.FindPlaceholder(phEl.Attribute("type")?.Value, phEl.Attribute("idx")?.Value)?.Transform;
                }
                if (xfrm is null) continue;

                XElement? blipFill = el.Element(NsP + "blipFill");
                XElement? blip = blipFill?.Element(NsA + "blip");
                string? embedId = blip?.Attribute(NsR + "embed")?.Value;
                byte[]? imageBytes = null;
                if (!string.IsNullOrWhiteSpace(embedId) && rels.TryGetValue(embedId, out string? imgTarget))
                {
                    string imgPath = ResolvePackagePath(partPath, imgTarget);
                    imageBytes = LoadMediaBytes(zip, imgPath, mediaCache);
                }

                if (imageBytes is null || imageBytes.Length == 0) continue;

                XElement? srcRectEl = blipFill?.Element(NsA + "srcRect");
                double cropL = Math.Clamp(ParseIntAttr(srcRectEl, "l", 0) / 100000.0, 0, 0.9);
                double cropT = Math.Clamp(ParseIntAttr(srcRectEl, "t", 0) / 100000.0, 0, 0.9);
                double cropR = Math.Clamp(ParseIntAttr(srcRectEl, "r", 0) / 100000.0, 0, 0.9);
                double cropB = Math.Clamp(ParseIntAttr(srcRectEl, "b", 0) / 100000.0, 0, 0.9);
                byte imgAlpha = 255;
                if (blip?.Element(NsA + "alphaModFix") is { } alphaMod)
                {
                    imgAlpha = (byte)Math.Clamp(Math.Round(ParseIntAttr(alphaMod, "amt", 100000) / 100000.0 * 255.0), 0, 255);
                }

                drawables.Add(new ImageDrawable
                {
                    IsPlaceholder = phEl is not null,
                    XPt = offsetXPt + xfrm.XPt * groupScaleX,
                    YPt = offsetYPt + xfrm.YPt * groupScaleY,
                    WPt = xfrm.WPt * groupScaleX,
                    HPt = xfrm.HPt * groupScaleY,
                    RotationDeg = xfrm.RotationDeg,
                    FlipH = xfrm.FlipH,
                    FlipV = xfrm.FlipV,
                    CropL = cropL,
                    CropT = cropT,
                    CropR = cropR,
                    CropB = cropB,
                    Alpha = imgAlpha,
                    ImageBytes = imageBytes,
                    Stroke = ParseStroke(spPr?.Element(NsA + "ln"), theme)
                });
            }
            else if (el.Name == NsP + "graphicFrame")
            {
                TransformBox? xfrm = ParseTransform(el.Element(NsP + "xfrm"));
                if (xfrm is null) continue;

                XElement? tbl = el.Descendants(NsA + "tbl").FirstOrDefault();
                if (tbl is not null)
                {
                    TableDrawable? table = ParseTable(
                        tbl,
                        offsetXPt + xfrm.XPt * groupScaleX,
                        offsetYPt + xfrm.YPt * groupScaleY,
                        xfrm.WPt * groupScaleX,
                        xfrm.HPt * groupScaleY,
                        theme);
                    if (table is not null)
                    {
                        drawables.Add(table);
                    }
                }
            }
            else if (el.Name == NsP + "grpSp")
            {
                XElement? grpSpPr = el.Element(NsP + "grpSpPr");
                TransformBox? grpXfrm = ParseTransform(grpSpPr?.Element(NsA + "xfrm"));
                double childOffsetX = offsetXPt;
                double childOffsetY = offsetYPt;
                double sx = groupScaleX;
                double sy = groupScaleY;

                if (grpXfrm is not null)
                {
                    childOffsetX += grpXfrm.XPt * groupScaleX;
                    childOffsetY += grpXfrm.YPt * groupScaleY;

                    XElement? chOff = grpSpPr?.Element(NsA + "xfrm")?.Element(NsA + "chOff");
                    XElement? chExt = grpSpPr?.Element(NsA + "xfrm")?.Element(NsA + "chExt");
                    double chX = ParseLongAttr(chOff, "x", 0) / EmusPerPoint;
                    double chY = ParseLongAttr(chOff, "y", 0) / EmusPerPoint;
                    double chW = ParseLongAttr(chExt, "cx", 0) / EmusPerPoint;
                    double chH = ParseLongAttr(chExt, "cy", 0) / EmusPerPoint;
                    if (chW > 0.5) sx = (grpXfrm.WPt * groupScaleX) / chW;
                    if (chH > 0.5) sy = (grpXfrm.HPt * groupScaleY) / chH;
                    childOffsetX -= chX * sx;
                    childOffsetY -= chY * sy;
                }

                ParseShapeTree(el, partPath, rels, zip, theme, mediaCache, parentLayer, drawables, placeholders, childOffsetX, childOffsetY, sx, sy);
            }
        }
    }

    private static TableDrawable? ParseTable(
        XElement tbl,
        double xPt,
        double yPt,
        double wPt,
        double hPt,
        ThemePalette theme)
    {
        var colWidths = tbl.Element(NsA + "tblGrid")?
            .Elements(NsA + "gridCol")
            .Select(c => ParseLongAttr(c, "w", 0) / EmusPerPoint)
            .ToList() ?? [];

        var rowElements = tbl.Elements(NsA + "tr").ToList();
        if (rowElements.Count == 0) return null;

        double totalGridW = colWidths.Sum();
        if (totalGridW <= 1 && wPt > 1)
        {
            int maxCols = rowElements.Max(r => r.Elements(NsA + "tc").Count());
            if (maxCols > 0)
            {
                colWidths = Enumerable.Repeat(wPt / maxCols, maxCols).ToList();
            }
        }
        else if (totalGridW > 1 && wPt > 1)
        {
            double scale = wPt / totalGridW;
            for (int i = 0; i < colWidths.Count; i++) colWidths[i] *= scale;
        }

        var rowHeights = rowElements.Select(r => Math.Max(18.0, ParseLongAttr(r, "h", 381000L) / EmusPerPoint)).ToList();
        double totalRowH = rowHeights.Sum();
        if (totalRowH > 1 && hPt > totalRowH)
        {
            double scale = hPt / totalRowH;
            for (int i = 0; i < rowHeights.Count; i++) rowHeights[i] *= scale;
        }

        var rows = new List<List<TableCellSpec>>(rowElements.Count);
        for (int r = 0; r < rowElements.Count; r++)
        {
            var rowCells = new List<TableCellSpec>();
            int colIdx = 0;
            foreach (XElement tc in rowElements[r].Elements(NsA + "tc"))
            {
                XElement? tcPr = tc.Element(NsA + "tcPr");
                SKColor? fill = null;
                if (tcPr?.Element(NsA + "solidFill") is { } solid)
                {
                    fill = ParseFirstColor(solid, theme);
                }
                else if (r == 0)
                {
                    fill = theme.Accent1.WithAlpha(36);
                }
                else if (r % 2 == 1)
                {
                    fill = new SKColor(245, 247, 250);
                }

                int gridSpan = Math.Max(1, ParseIntAttr(tc, "gridSpan", 1));
                int rowSpan = Math.Max(1, ParseIntAttr(tc, "rowSpan", 1));
                bool hMerge = ParseBoolAttr(tc, "hMerge");
                bool vMerge = ParseBoolAttr(tc, "vMerge");

                List<TextParagraphSpec> paras = ParseTextBody(tc.Element(NsA + "txBody"), theme, null, null, out _, out _, defaultFontSizePt: r == 0 ? 12.5 : 11.5);
                if (r == 0)
                {
                    foreach (var p in paras)
                        foreach (var run in p.Runs)
                            run.Bold = true;
                }

                rowCells.Add(new TableCellSpec
                {
                    ColumnIndex = colIdx,
                    GridSpan = gridSpan,
                    RowSpan = rowSpan,
                    IsMergedContinuation = hMerge || vMerge,
                    Background = fill,
                    Paragraphs = paras
                });
                colIdx++;
            }
            rows.Add(rowCells);
        }

        return new TableDrawable
        {
            XPt = xPt,
            YPt = yPt,
            WPt = wPt,
            HPt = hPt,
            ColumnWidthsPt = colWidths,
            RowHeightsPt = rowHeights,
            Rows = rows,
            BorderColor = theme.Dark2.WithAlpha(90)
        };
    }

    private static List<TextParagraphSpec> ParseTextBody(
        XElement? txBody,
        ThemePalette theme,
        string? placeholderType,
        XElement? shapeStyle,
        out string verticalAnchor,
        out (float Left, float Top, float Right, float Bottom) bodyInsets,
        double? defaultFontSizePt = null)
    {
        XElement? bodyPr = txBody?.Element(NsA + "bodyPr");
        verticalAnchor = bodyPr?.Attribute("anchor")?.Value ?? "t";
        bodyInsets = (
            (float)(ParseLongAttr(bodyPr, "lIns", 91440L) / EmusPerPoint),
            (float)(ParseLongAttr(bodyPr, "tIns", 45720L) / EmusPerPoint),
            (float)(ParseLongAttr(bodyPr, "rIns", 91440L) / EmusPerPoint),
            (float)(ParseLongAttr(bodyPr, "bIns", 45720L) / EmusPerPoint));

        var result = new List<TextParagraphSpec>();
        if (txBody is null) return result;

        double baseFontPt = defaultFontSizePt ?? InferPlaceholderFontSize(placeholderType);
        SKColor? styleFontColor = shapeStyle?.Element(NsA + "fontRef") is { } fRef ? ParseFirstColor(fRef, theme) : null;
        SKColor fallbackTextColor = styleFontColor ?? theme.ResolvedText1;
        XElement? lstStyle = txBody.Element(NsA + "lstStyle");

        int autoIndex = 1;
        foreach (XElement pEl in txBody.Elements(NsA + "p"))
        {
            XElement? pPr = pEl.Element(NsA + "pPr");
            int lvl = Math.Clamp(ParseIntAttr(pPr, "lvl", 0), 0, 8);
            string align = pPr?.Attribute("algn")?.Value ??
                           (string.Equals(placeholderType, "ctrTitle", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(placeholderType, "subTitle", StringComparison.OrdinalIgnoreCase)
                               ? "ctr"
                               : "l");

            XElement? lvlPPr = lstStyle?.Element(NsA + $"lvl{lvl + 1}pPr");
            XElement? defRPr = pPr?.Element(NsA + "defRPr") ?? lvlPPr?.Element(NsA + "defRPr");

            double lineSpacingMult = 1.18;
            if (pPr?.Element(NsA + "lnSpc")?.Element(NsA + "spcPct") is { } spcPct)
            {
                lineSpacingMult = Math.Clamp(ParseIntAttr(spcPct, "val", 118000) / 100000.0, 0.9, 2.5);
            }

            double indentPt = lvl * 18.0;
            if (pPr?.Attribute("marL") is { } marLAttr && long.TryParse(marLAttr.Value, out long marL))
            {
                indentPt = Math.Max(0, marL / EmusPerPoint);
            }

            string? bulletPrefix = null;
            bool hasBuNone = pPr?.Element(NsA + "buNone") is not null;
            if (!hasBuNone)
            {
                if (pPr?.Element(NsA + "buChar") is { } buChar && !string.IsNullOrEmpty(buChar.Attribute("char")?.Value))
                {
                    bulletPrefix = buChar.Attribute("char")!.Value + " ";
                }
                else if (pPr?.Element(NsA + "buAutoNum") is not null)
                {
                    bulletPrefix = $"{autoIndex++}. ";
                }
                else if (lvl > 0 || string.Equals(placeholderType, "body", StringComparison.OrdinalIgnoreCase))
                {
                    // Check if paragraph contains non-empty runs and not explicitly single-block subtitle
                    if (pEl.Elements(NsA + "r").Any(r => !string.IsNullOrWhiteSpace(r.Element(NsA + "t")?.Value)) && lvl > 0)
                    {
                        bulletPrefix = "• ";
                    }
                }
            }

            var runs = new List<TextRunSpec>();
            foreach (XElement child in pEl.Elements())
            {
                if (child.Name == NsA + "r" || child.Name == NsA + "fld")
                {
                    string text = child.Element(NsA + "t")?.Value ?? string.Empty;
                    if (text.Length == 0) continue;

                    XElement? rPr = child.Element(NsA + "rPr");
                    if (string.Equals(rPr?.Attribute("cap")?.Value, "all", StringComparison.OrdinalIgnoreCase))
                    {
                        text = text.ToUpperInvariant();
                    }

                    double szPt = baseFontPt - Math.Min(6, lvl * 2);
                    if (ParseIntAttr(rPr, "sz", 0) is int rSz && rSz > 0) szPt = rSz / 100.0;
                    else if (ParseIntAttr(defRPr, "sz", 0) is int dSz && dSz > 0) szPt = dSz / 100.0;

                    bool bold = ParseBoolAttr(rPr, "b") || ParseBoolAttr(defRPr, "b") ||
                                string.Equals(placeholderType, "title", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(placeholderType, "ctrTitle", StringComparison.OrdinalIgnoreCase);
                    bool italic = ParseBoolAttr(rPr, "i") || ParseBoolAttr(defRPr, "i");
                    bool underline = !string.Equals(rPr?.Attribute("u")?.Value, "none", StringComparison.OrdinalIgnoreCase) &&
                                     rPr?.Attribute("u") is not null;

                    SKColor color = ParseFirstColor(rPr?.Element(NsA + "solidFill"), theme)
                        ?? ParseFirstColor(defRPr?.Element(NsA + "solidFill"), theme)
                        ?? fallbackTextColor;

                    string? fontFamily = rPr?.Element(NsA + "latin")?.Attribute("typeface")?.Value
                        ?? defRPr?.Element(NsA + "latin")?.Attribute("typeface")?.Value;
                    if (fontFamily == "+mj-lt") fontFamily = theme.MajorFont;
                    else if (fontFamily == "+mn-lt") fontFamily = theme.MinorFont;

                    runs.Add(new TextRunSpec
                    {
                        Text = text,
                        FontSizePt = Math.Clamp(szPt, 6.0, 96.0),
                        Bold = bold,
                        Italic = italic,
                        Underline = underline,
                        Color = color,
                        FontFamily = fontFamily
                    });
                }
                else if (child.Name == NsA + "br")
                {
                    runs.Add(new TextRunSpec
                    {
                        Text = "\n",
                        FontSizePt = baseFontPt,
                        Color = fallbackTextColor
                    });
                }
            }

            result.Add(new TextParagraphSpec
            {
                Alignment = align,
                IndentPt = indentPt,
                LineSpacingMult = lineSpacingMult,
                BulletPrefix = bulletPrefix,
                Runs = runs,
                DefaultFontSizePt = Math.Max(8.0, baseFontPt - lvl * 2),
                DefaultColor = fallbackTextColor
            });
        }

        return result;
    }

    private static void RenderSlideToCanvas(
        SKCanvas canvas,
        int pixelWidth,
        int pixelHeight,
        double scale,
        CachedPresentation deck,
        SlideData slide)
    {
        canvas.Clear(SKColors.White);
        canvas.Save();
        canvas.Scale((float)scale, (float)scale);

        float slideW = (float)deck.SlideSize.WidthPoints;
        float slideH = (float)deck.SlideSize.HeightPoints;
        var slideRect = SKRect.Create(0, 0, slideW, slideH);

        // 1. Background
        DrawBackground(canvas, slideRect, slide.Background, deck.Theme);

        // 2. Drawables in slide tree order
        foreach (SlideDrawable drawable in slide.Drawables)
        {
            switch (drawable)
            {
                case ShapeDrawable shape:
                    DrawShape(canvas, shape);
                    break;
                case ImageDrawable img:
                    DrawImage(canvas, img);
                    break;
                case TableDrawable tbl:
                    DrawTable(canvas, tbl);
                    break;
            }
        }

        canvas.Restore();
    }

    private static void DrawBackground(SKCanvas canvas, SKRect rect, BackgroundSpec bg, ThemePalette theme)
    {
        if (bg.ImageBytes is not null && bg.ImageBytes.Length > 0)
        {
            using var imgBmp = SKBitmap.Decode(bg.ImageBytes);
            if (imgBmp is not null)
            {
                using var skImg = SKImage.FromBitmap(imgBmp);
                using var paint = new SKPaint { IsAntialias = true };
                canvas.DrawImage(skImg, rect, HighSampling, paint);
                return;
            }
        }

        if (bg.GradientColors is { Count: >= 2 })
        {
            using var paint = new SKPaint
            {
                IsAntialias = true,
                Shader = CreateGradientShader(rect, bg.GradientColors, bg.GradientPositions, bg.GradientAngleDeg)
            };
            canvas.DrawRect(rect, paint);
            return;
        }

        using var solidPaint = new SKPaint { Color = bg.SolidColor ?? SKColors.White };
        canvas.DrawRect(rect, solidPaint);
    }

    private static void DrawShape(SKCanvas canvas, ShapeDrawable shape)
    {
        var rect = SKRect.Create((float)shape.XPt, (float)shape.YPt, (float)shape.WPt, (float)shape.HPt);

        canvas.Save();
        if (Math.Abs(shape.RotationDeg) > 0.05)
        {
            canvas.RotateDegrees((float)shape.RotationDeg, rect.MidX, rect.MidY);
        }

        bool isLine = string.Equals(shape.Geometry, "line", StringComparison.OrdinalIgnoreCase) ||
                      shape.Geometry.Contains("Connector", StringComparison.OrdinalIgnoreCase);

        if (isLine)
        {
            if (shape.Stroke is not null)
            {
                using var linePaint = new SKPaint
                {
                    IsAntialias = true,
                    Style = SKPaintStyle.Stroke,
                    Color = shape.Stroke.Color,
                    StrokeWidth = (float)Math.Max(0.75, shape.Stroke.WidthPt)
                };
                float x1 = shape.FlipH ? rect.Right : rect.Left;
                float y1 = shape.FlipV ? rect.Bottom : rect.Top;
                float x2 = shape.FlipH ? rect.Left : rect.Right;
                float y2 = shape.FlipV ? rect.Top : rect.Bottom;
                canvas.DrawLine(x1, y1, x2, y2, linePaint);
            }
        }
        else
        {
            // Fill
            if (shape.Fill is not null)
            {
                DrawFill(canvas, rect, shape.Geometry, shape.Fill);
            }

            // Stroke
            if (shape.Stroke is not null)
            {
                using var strokePaint = new SKPaint
                {
                    IsAntialias = true,
                    Style = SKPaintStyle.Stroke,
                    Color = shape.Stroke.Color,
                    StrokeWidth = (float)Math.Max(0.75, shape.Stroke.WidthPt)
                };
                DrawGeometryShape(canvas, rect, shape.Geometry, strokePaint);
            }
        }

        if (shape.Paragraphs.Count > 0)
        {
            DrawParagraphsInRect(canvas, rect, shape.Paragraphs, shape.VerticalAnchor,
                shape.PadLeft, shape.PadTop, shape.PadRight, shape.PadBottom);
        }

        canvas.Restore();
    }

    private static void DrawFill(SKCanvas canvas, SKRect rect, string geometry, FillSpec fill)
    {
        if (fill.ImageBytes is not null && fill.ImageBytes.Length > 0)
        {
            using var bmp = SKBitmap.Decode(fill.ImageBytes);
            if (bmp is not null)
            {
                canvas.Save();
                if (string.Equals(geometry, "ellipse", StringComparison.OrdinalIgnoreCase))
                {
                    var pb = new SKPathBuilder();
                    pb.AddOval(rect);
                    using var path = pb.Detach();
                    canvas.ClipPath(path, SKClipOperation.Intersect, true);
                }
                using var skImg = SKImage.FromBitmap(bmp);
                using var imgPaint = new SKPaint { IsAntialias = true };
                canvas.DrawImage(skImg, rect, HighSampling, imgPaint);
                canvas.Restore();
                return;
            }
        }

        if (fill.GradientColors is { Count: >= 2 })
        {
            using var gradPaint = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Fill,
                Shader = CreateGradientShader(rect, fill.GradientColors, fill.GradientPositions, fill.GradientAngleDeg)
            };
            DrawGeometryShape(canvas, rect, geometry, gradPaint);
            return;
        }

        if (fill.SolidColor.HasValue && fill.SolidColor.Value.Alpha > 0)
        {
            using var paint = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Fill,
                Color = fill.SolidColor.Value
            };
            DrawGeometryShape(canvas, rect, geometry, paint);
        }
    }

    private static void DrawGeometryShape(SKCanvas canvas, SKRect rect, string geometry, SKPaint paint)
    {
        if (string.Equals(geometry, "ellipse", StringComparison.OrdinalIgnoreCase))
        {
            canvas.DrawOval(rect, paint);
            return;
        }

        if (string.Equals(geometry, "roundRect", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(geometry, "snip1Rect", StringComparison.OrdinalIgnoreCase))
        {
            float radius = Math.Min(rect.Width, rect.Height) * 0.12f;
            canvas.DrawRoundRect(rect, radius, radius, paint);
            return;
        }

        if (string.Equals(geometry, "triangle", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(geometry, "rtTriangle", StringComparison.OrdinalIgnoreCase))
        {
            var pb = new SKPathBuilder();
            if (string.Equals(geometry, "rtTriangle", StringComparison.OrdinalIgnoreCase))
            {
                pb.MoveTo(rect.Left, rect.Top);
                pb.LineTo(rect.Left, rect.Bottom);
                pb.LineTo(rect.Right, rect.Bottom);
            }
            else
            {
                pb.MoveTo(rect.MidX, rect.Top);
                pb.LineTo(rect.Right, rect.Bottom);
                pb.LineTo(rect.Left, rect.Bottom);
            }
            pb.Close();
            using var path = pb.Detach();
            canvas.DrawPath(path, paint);
            return;
        }

        if (string.Equals(geometry, "rightArrow", StringComparison.OrdinalIgnoreCase))
        {
            var pb = new SKPathBuilder();
            float headW = Math.Min(rect.Width * 0.42f, rect.Height * 0.65f);
            float shaftInset = rect.Height * 0.24f;
            float shaftEnd = rect.Right - headW;
            pb.MoveTo(rect.Left, rect.Top + shaftInset);
            pb.LineTo(shaftEnd, rect.Top + shaftInset);
            pb.LineTo(shaftEnd, rect.Top);
            pb.LineTo(rect.Right, rect.MidY);
            pb.LineTo(shaftEnd, rect.Bottom);
            pb.LineTo(shaftEnd, rect.Bottom - shaftInset);
            pb.LineTo(rect.Left, rect.Bottom - shaftInset);
            pb.Close();
            using var path = pb.Detach();
            canvas.DrawPath(path, paint);
            return;
        }

        canvas.DrawRect(rect, paint);
    }

    private static void DrawImage(SKCanvas canvas, ImageDrawable img)
    {
        using var bmp = SKBitmap.Decode(img.ImageBytes);
        if (bmp is null) return;

        var rect = SKRect.Create((float)img.XPt, (float)img.YPt, (float)img.WPt, (float)img.HPt);
        canvas.Save();
        if (Math.Abs(img.RotationDeg) > 0.05)
        {
            canvas.RotateDegrees((float)img.RotationDeg, rect.MidX, rect.MidY);
        }

        using var skImg = SKImage.FromBitmap(bmp);
        using var paint = new SKPaint { IsAntialias = true, Color = new SKColor(255, 255, 255, img.Alpha) };

        if (img.CropL > 0 || img.CropT > 0 || img.CropR > 0 || img.CropB > 0)
        {
            float sx = (float)(img.CropL * bmp.Width);
            float sy = (float)(img.CropT * bmp.Height);
            float sw = (float)Math.Max(1, bmp.Width * (1.0 - img.CropL - img.CropR));
            float sh = (float)Math.Max(1, bmp.Height * (1.0 - img.CropT - img.CropB));
            canvas.DrawImage(skImg, SKRect.Create(sx, sy, sw, sh), rect, HighSampling, paint);
        }
        else
        {
            canvas.DrawImage(skImg, rect, HighSampling, paint);
        }

        if (img.Stroke is not null)
        {
            using var strokePaint = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                Color = img.Stroke.Color,
                StrokeWidth = (float)Math.Max(0.75, img.Stroke.WidthPt)
            };
            canvas.DrawRect(rect, strokePaint);
        }

        canvas.Restore();
    }

    private static void DrawTable(SKCanvas canvas, TableDrawable tbl)
    {
        double curY = tbl.YPt;
        for (int r = 0; r < tbl.Rows.Count; r++)
        {
            double rowH = r < tbl.RowHeightsPt.Count ? tbl.RowHeightsPt[r] : 24.0;
            var cells = tbl.Rows[r];
            double curX = tbl.XPt;

            for (int c = 0; c < cells.Count; c++)
            {
                TableCellSpec cell = cells[c];
                double colW = 0;
                for (int span = 0; span < cell.GridSpan && (c + span) < tbl.ColumnWidthsPt.Count; span++)
                {
                    colW += tbl.ColumnWidthsPt[c + span];
                }
                if (colW <= 1) colW = tbl.WPt / Math.Max(1, cells.Count);

                if (!cell.IsMergedContinuation)
                {
                    double cellH = 0;
                    for (int span = 0; span < cell.RowSpan && (r + span) < tbl.RowHeightsPt.Count; span++)
                    {
                        cellH += tbl.RowHeightsPt[r + span];
                    }
                    if (cellH <= 1) cellH = rowH;

                    var cellRect = SKRect.Create((float)curX, (float)curY, (float)colW, (float)cellH);

                    if (cell.Background.HasValue)
                    {
                        using var bgPaint = new SKPaint { Color = cell.Background.Value, IsAntialias = true };
                        canvas.DrawRect(cellRect, bgPaint);
                    }

                    using var borderPaint = new SKPaint
                    {
                        Color = tbl.BorderColor,
                        Style = SKPaintStyle.Stroke,
                        StrokeWidth = 0.8f,
                        IsAntialias = true
                    };
                    canvas.DrawRect(cellRect, borderPaint);

                    if (cell.Paragraphs.Count > 0)
                    {
                        DrawParagraphsInRect(canvas, cellRect, cell.Paragraphs, "ctr", padH: 5f, padV: 3f);
                    }
                }

                curX += colW;
            }
            curY += rowH;
        }
    }

    private static List<RenderedLine> LayoutParagraphs(
        IReadOnlyList<TextParagraphSpec> paragraphs,
        float availW)
    {
        var allLines = new List<RenderedLine>();

        foreach (TextParagraphSpec para in paragraphs)
        {
            float leftMargin = (float)para.IndentPt;
            float lineMaxW = Math.Max(20f, availW - leftMargin);

            var lineSegments = new List<RenderedSegment>();
            float curLineW = 0f;
            bool isFirstLineOfPara = true;

            if (!string.IsNullOrEmpty(para.BulletPrefix) && para.Runs.Count > 0)
            {
                TextRunSpec first = para.Runs[0];
                using var bulletFont = CreateSkFont(first);
                float bw = bulletFont.MeasureText(para.BulletPrefix);
                lineSegments.Add(new RenderedSegment(para.BulletPrefix, first with { Bold = false, Italic = false, Underline = false }, bw));
                curLineW += bw;
            }

            foreach (TextRunSpec run in para.Runs)
            {
                if (run.Text == "\n")
                {
                    allLines.Add(new RenderedLine(para.Alignment, isFirstLineOfPara ? Math.Max(0f, leftMargin - 10f) : leftMargin, lineSegments));
                    lineSegments = new List<RenderedSegment>();
                    curLineW = 0f;
                    isFirstLineOfPara = false;
                    continue;
                }

                using var font = CreateSkFont(run);
                foreach (string token in SplitWordsKeepingSpaces(run.Text))
                {
                    if (token == "\n")
                    {
                        allLines.Add(new RenderedLine(para.Alignment, isFirstLineOfPara ? Math.Max(0f, leftMargin - 10f) : leftMargin, lineSegments));
                        lineSegments = new List<RenderedSegment>();
                        curLineW = 0f;
                        isFirstLineOfPara = false;
                        continue;
                    }

                    float tokW = font.MeasureText(token);
                    if (curLineW > 0 && curLineW + tokW > lineMaxW && !string.IsNullOrWhiteSpace(token))
                    {
                        allLines.Add(new RenderedLine(para.Alignment, isFirstLineOfPara ? Math.Max(0f, leftMargin - 10f) : leftMargin, lineSegments));
                        lineSegments = new List<RenderedSegment>();
                        curLineW = 0f;
                        isFirstLineOfPara = false;

                        string trimmed = token.TrimStart();
                        if (trimmed.Length == 0) continue;
                        tokW = font.MeasureText(trimmed);
                        lineSegments.Add(new RenderedSegment(trimmed, run, tokW));
                        curLineW += tokW;
                    }
                    else
                    {
                        lineSegments.Add(new RenderedSegment(token, run, tokW));
                        curLineW += tokW;
                    }
                }
            }

            if (lineSegments.Count > 0)
            {
                allLines.Add(new RenderedLine(para.Alignment, isFirstLineOfPara ? Math.Max(0f, leftMargin - 10f) : leftMargin, lineSegments));
            }
            else if (para.Runs.Count == 0)
            {
                allLines.Add(new RenderedLine(para.Alignment, leftMargin, []));
            }
        }

        return allLines;
    }

    private static void DrawParagraphsInRect(
        SKCanvas canvas,
        SKRect rect,
        IReadOnlyList<TextParagraphSpec> paragraphs,
        string verticalAnchor,
        float padH = 8f,
        float padV = 5f)
        => DrawParagraphsInRect(canvas, rect, paragraphs, verticalAnchor, padH, padV, padH, padV);

    private static void DrawParagraphsInRect(
        SKCanvas canvas,
        SKRect rect,
        IReadOnlyList<TextParagraphSpec> paragraphs,
        string verticalAnchor,
        float padLeft,
        float padTop,
        float padRight,
        float padBottom)
    {
        float availW = Math.Max(16f, rect.Width - padLeft - padRight);
        List<RenderedLine> lines = LayoutParagraphs(paragraphs, availW);
        if (lines.Count == 0) return;

        float totalTextH = 0f;
        var lineHeights = new float[lines.Count];
        for (int i = 0; i < lines.Count; i++)
        {
            float maxFont = lines[i].Segments.Count > 0
                ? lines[i].Segments.Max(s => (float)s.Run.FontSizePt)
                : 12f;
            float lh = maxFont * 1.15f;
            lineHeights[i] = lh;
            totalTextH += lh;
        }

        float startY = verticalAnchor switch
        {
            "ctr" => rect.Top + Math.Max(padTop, (rect.Height - totalTextH) * 0.5f),
            "b" => rect.Bottom - padBottom - totalTextH,
            _ => rect.Top + padTop
        };

        canvas.Save();
        canvas.ClipRect(rect);

        float curY = startY;
        for (int i = 0; i < lines.Count; i++)
        {
            RenderedLine line = lines[i];
            float lh = lineHeights[i];
            if (curY > rect.Bottom + lh) break;

            float lineW = line.Segments.Sum(s => s.Width);
            float lineX = line.Alignment switch
            {
                "ctr" => rect.Left + padLeft + line.LeftOffset + Math.Max(0f, (availW - line.LeftOffset - lineW) * 0.5f),
                "r" => rect.Right - padRight - lineW,
                _ => rect.Left + padLeft + line.LeftOffset
            };

            float maxFont = line.Segments.Count > 0
                ? line.Segments.Max(s => (float)s.Run.FontSizePt)
                : 12f;
            float baselineY = curY + maxFont;

            float segX = lineX;
            foreach (RenderedSegment seg in line.Segments)
            {
                if (!string.IsNullOrEmpty(seg.Text))
                {
                    using var font = CreateSkFont(seg.Run);
                    using var paint = CreateFillPaint(seg.Run);
                    canvas.DrawText(seg.Text, segX, baselineY, SKTextAlign.Left, font, paint);
                    if (seg.Run.Underline)
                    {
                        using var uPaint = new SKPaint { Color = seg.Run.Color, StrokeWidth = 0.8f, IsAntialias = true };
                        canvas.DrawLine(segX, baselineY + 1.5f, segX + seg.Width, baselineY + 1.5f, uPaint);
                    }
                }
                segX += seg.Width;
            }

            curY += lh;
        }

        canvas.Restore();
    }

    private static void CollectWordsFromDrawables(
        IReadOnlyList<SlideDrawable> drawables,
        double slideW,
        double slideH,
        List<PdfWordBox> words,
        StringBuilder plainSb)
    {
        foreach (SlideDrawable drawable in drawables)
        {
            switch (drawable)
            {
                case ShapeDrawable shape when shape.Paragraphs.Count > 0:
                    ExtractWordsFromRect(
                        SKRect.Create((float)shape.XPt, (float)shape.YPt, (float)shape.WPt, (float)shape.HPt),
                        shape.Paragraphs,
                        shape.VerticalAnchor,
                        slideW,
                        slideH,
                        words,
                        plainSb);
                    break;
                case TableDrawable tbl:
                    double curY = tbl.YPt;
                    for (int r = 0; r < tbl.Rows.Count; r++)
                    {
                        double rowH = r < tbl.RowHeightsPt.Count ? tbl.RowHeightsPt[r] : 24.0;
                        double curX = tbl.XPt;
                        for (int c = 0; c < tbl.Rows[r].Count; c++)
                        {
                            double colW = c < tbl.ColumnWidthsPt.Count ? tbl.ColumnWidthsPt[c] : tbl.WPt / Math.Max(1, tbl.Rows[r].Count);
                            if (tbl.Rows[r][c].Paragraphs.Count > 0)
                            {
                                ExtractWordsFromRect(
                                    SKRect.Create((float)curX, (float)curY, (float)colW, (float)rowH),
                                    tbl.Rows[r][c].Paragraphs,
                                    "ctr",
                                    slideW,
                                    slideH,
                                    words,
                                    plainSb,
                                    padH: 5f,
                                    padV: 3f);
                            }
                            curX += colW;
                        }
                        curY += rowH;
                    }
                    break;
            }
        }
    }

    private static void ExtractWordsFromRect(
        SKRect rect,
        IReadOnlyList<TextParagraphSpec> paragraphs,
        string verticalAnchor,
        double slideW,
        double slideH,
        List<PdfWordBox> words,
        StringBuilder plainSb,
        float padH = 8f,
        float padV = 5f)
    {
        float availW = Math.Max(16f, rect.Width - padH * 2);
        List<RenderedLine> lines = LayoutParagraphs(paragraphs, availW);
        if (lines.Count == 0) return;

        float totalTextH = 0f;
        var lineHeights = new float[lines.Count];
        for (int i = 0; i < lines.Count; i++)
        {
            float maxFont = lines[i].Segments.Count > 0 ? lines[i].Segments.Max(s => (float)s.Run.FontSizePt) : 12f;
            float lh = maxFont * 1.24f;
            lineHeights[i] = lh;
            totalTextH += lh;
        }

        float curY = verticalAnchor switch
        {
            "ctr" => rect.Top + Math.Max(padV, (rect.Height - totalTextH) * 0.5f),
            "b" => rect.Bottom - padV - totalTextH,
            _ => rect.Top + padV
        };

        for (int i = 0; i < lines.Count; i++)
        {
            RenderedLine line = lines[i];
            float lh = lineHeights[i];
            float lineW = line.Segments.Sum(s => s.Width);
            float segX = line.Alignment switch
            {
                "ctr" => rect.Left + padH + line.LeftOffset + Math.Max(0f, (availW - line.LeftOffset - lineW) * 0.5f),
                "r" => rect.Right - padH - lineW,
                _ => rect.Left + padH + line.LeftOffset
            };

            foreach (RenderedSegment seg in line.Segments)
            {
                string trimmed = seg.Text.Trim();
                if (!string.IsNullOrEmpty(trimmed) && slideW > 0 && slideH > 0)
                {
                    if (plainSb.Length > 0) plainSb.Append(' ');
                    plainSb.Append(trimmed);

                    double nx = Math.Clamp(segX / slideW, 0, 1);
                    double ny = Math.Clamp(curY / slideH, 0, 1);
                    double nw = Math.Clamp(seg.Width / slideW, 0.002, 1.0 - nx);
                    double nh = Math.Clamp(lh / slideH, 0.005, 1.0 - ny);
                    words.Add(new PdfWordBox(trimmed, new NormalizedRect(nx, ny, nw, nh)));
                }
                segX += seg.Width;
            }
            curY += lh;
        }
    }

    private static string? TryConvertLegacyPptToPptx(string pptPath, DateTime lastWriteUtc)
    {
        Directory.CreateDirectory(PptCacheRoot);
        string hashKey = $"{pptPath}|{lastWriteUtc.Ticks}".GetHashCode().ToString("X8");
        string safeBase = string.Concat(Path.GetFileNameWithoutExtension(pptPath)
            .Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));
        string cachedPptx = Path.Combine(PptCacheRoot, $"{safeBase}_{hashKey}.pptx");

        if (File.Exists(cachedPptx) && new FileInfo(cachedPptx).Length > 0)
        {
            return cachedPptx;
        }

        // 1. Try Microsoft PowerPoint COM automation if Office is installed
        try
        {
            Type? ppType = Type.GetTypeFromProgID("PowerPoint.Application");
            if (ppType is not null)
            {
                object? ppApp = Activator.CreateInstance(ppType);
                if (ppApp is not null)
                {
                    object? presentations = null;
                    object? pres = null;
                    try
                    {
                        presentations = ppType.InvokeMember("Presentations", System.Reflection.BindingFlags.GetProperty, null, ppApp, null);
                        if (presentations is not null)
                        {
                            // Open(FileName, ReadOnly=-1, Untitled=0, WithWindow=0)
                            pres = presentations.GetType().InvokeMember(
                                "Open",
                                System.Reflection.BindingFlags.InvokeMethod,
                                null,
                                presentations,
                                [pptPath, -1, 0, 0]);

                            if (pres is not null)
                            {
                                // ppSaveAsOpenXMLPresentation = 24
                                pres.GetType().InvokeMember(
                                    "SaveAs",
                                    System.Reflection.BindingFlags.InvokeMethod,
                                    null,
                                    pres,
                                    [cachedPptx, 24]);
                                pres.GetType().InvokeMember("Close", System.Reflection.BindingFlags.InvokeMethod, null, pres, null);
                                if (File.Exists(cachedPptx) && new FileInfo(cachedPptx).Length > 0)
                                {
                                    return cachedPptx;
                                }
                            }
                        }
                    }
                    finally
                    {
                        try { if (pres is not null) Marshal.FinalReleaseComObject(pres); } catch { }
                        try { if (presentations is not null) Marshal.FinalReleaseComObject(presentations); } catch { }
                        try
                        {
                            ppType.InvokeMember("Quit", System.Reflection.BindingFlags.InvokeMethod, null, ppApp, null);
                            Marshal.FinalReleaseComObject(ppApp);
                        }
                        catch { }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[PPT COM] Fallback unavailable: {ex.Message}");
        }

        // 2. Try LibreOffice headless conversion if soffice.exe exists
        string[] loCandidates =
        [
            @"C:\Program Files\LibreOffice\program\soffice.exe",
            @"C:\Program Files (x86)\LibreOffice\program\soffice.exe"
        ];
        string? soffice = loCandidates.FirstOrDefault(File.Exists);
        if (!string.IsNullOrEmpty(soffice))
        {
            try
            {
                string tempDir = Path.Combine(PptCacheRoot, "lo_" + hashKey);
                Directory.CreateDirectory(tempDir);
                var psi = new ProcessStartInfo
                {
                    FileName = soffice,
                    Arguments = $"--headless --convert-to pptx --outdir \"{tempDir}\" \"{pptPath}\"",
                    CreateNoWindow = true,
                    UseShellExecute = false
                };
                using var proc = Process.Start(psi);
                proc?.WaitForExit(20000);
                string produced = Path.Combine(tempDir, Path.GetFileNameWithoutExtension(pptPath) + ".pptx");
                if (File.Exists(produced))
                {
                    File.Copy(produced, cachedPptx, overwrite: true);
                    return cachedPptx;
                }
            }
            catch { }
        }

        return null;
    }

    private static CachedPresentation BuildLegacyBinaryFallbackPresentation(string filePath, DateTime lastWriteUtc)
    {
        // Best-effort UTF-16LE readable string extraction from binary .ppt so users still get a readable slide preview
        byte[] raw = File.ReadAllBytes(filePath);
        var chunks = ExtractBinaryReadableStrings(raw);

        var slides = new List<SlideData>();
        var bookmarks = new List<PdfBookmarkItem>();
        const double wPt = 960.0;
        const double hPt = 540.0;
        var theme = ThemePalette.Default;

        int perSlide = 12;
        int totalSlides = Math.Max(1, (int)Math.Ceiling(chunks.Count / (double)perSlide));
        for (int s = 0; s < totalSlides; s++)
        {
            var slice = chunks.Skip(s * perSlide).Take(perSlide).ToList();
            var paras = new List<TextParagraphSpec>
            {
                new()
                {
                    Alignment = "l",
                    Runs =
                    [
                        new TextRunSpec
                        {
                            Text = s == 0
                                ? $"{Path.GetFileName(filePath)} (Legacy .ppt • Read-Only Text Preview)"
                                : $"{Path.GetFileName(filePath)} — Section {s + 1}",
                            FontSizePt = 20,
                            Bold = true,
                            Color = new SKColor(0x1E, 0x29, 0x3B)
                        }
                    ]
                }
            };

            if (s == 0 && slice.Count == 0)
            {
                paras.Add(new TextParagraphSpec
                {
                    Alignment = "l",
                    Runs =
                    [
                        new TextRunSpec
                        {
                            Text = "Tip: Save as .pptx for full slide layout, charts, and graphics rendering (Microsoft PowerPoint/LibreOffice was not detected to auto-convert this legacy .ppt file).",
                            FontSizePt = 14,
                            Color = new SKColor(0x47, 0x55, 0x69)
                        }
                    ]
                });
            }
            else
            {
                foreach (string line in slice)
                {
                    paras.Add(new TextParagraphSpec
                    {
                        Alignment = "l",
                        IndentPt = 10,
                        BulletPrefix = "• ",
                        Runs =
                        [
                            new TextRunSpec
                            {
                                Text = line,
                                FontSizePt = 14,
                                Color = new SKColor(0x33, 0x41, 0x55)
                            }
                        ]
                    });
                }
            }

            var shape = new ShapeDrawable
            {
                XPt = 48,
                YPt = 40,
                WPt = wPt - 96,
                HPt = hPt - 80,
                Geometry = "roundRect",
                Fill = new FillSpec { SolidColor = new SKColor(0xF8, 0xFA, 0xFC) },
                Stroke = new StrokeSpec { Color = new SKColor(0xCB, 0xD5, 0xE1), WidthPt = 1.2 },
                Paragraphs = paras,
                VerticalAnchor = "t"
            };

            var words = new List<PdfWordBox>();
            var sb = new StringBuilder();
            CollectWordsFromDrawables([shape], wPt, hPt, words, sb);

            slides.Add(new SlideData
            {
                SlideNumber = s + 1,
                Title = $"Slide {s + 1}",
                Background = new BackgroundSpec { SolidColor = SKColors.White },
                Drawables = [shape],
                Words = words,
                PlainText = sb.ToString().Trim()
            });

            bookmarks.Add(new PdfBookmarkItem { Title = $"Section {s + 1}", PageNumber = s + 1 });
        }

        return new CachedPresentation
        {
            FilePath = filePath,
            LastWriteUtc = lastWriteUtc,
            Title = Path.GetFileNameWithoutExtension(filePath),
            FormatBadge = "PPT • Read-Only",
            SlideSize = new PdfPageSize(wPt, hPt),
            Slides = slides,
            Bookmarks = bookmarks,
            Theme = theme,
            MediaCache = new Dictionary<string, byte[]>()
        };
    }

    private static List<string> ExtractBinaryReadableStrings(byte[] raw)
    {
        var results = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Scan UTF-16LE sequences typical of PowerPoint Document streams
        var sb = new StringBuilder();
        for (int i = 0; i + 1 < raw.Length; i += 2)
        {
            char c = (char)(raw[i] | (raw[i + 1] << 8));
            if (c >= 32 && c <= 0xFFEF && !char.IsControl(c))
            {
                sb.Append(c);
            }
            else
            {
                FlushCandidate(sb, seen, results);
                sb.Clear();
            }
        }
        FlushCandidate(sb, seen, results);
        return results;

        static void FlushCandidate(StringBuilder buf, HashSet<string> dedup, List<string> dest)
        {
            if (buf.Length < 4) return;
            string s = buf.ToString().Trim();
            if (s.Length < 4 || s.Length > 400) return;
            if (!s.Any(char.IsLetter)) return;
            if (s.Contains("Microsoft", StringComparison.OrdinalIgnoreCase) && s.Length < 25) return;
            if (dedup.Add(s)) dest.Add(s);
        }
    }

    // ---------- OpenXML Parsing Helpers ----------

    private static string? FindSlideTitle(SlideLayer layer)
    {
        foreach (ShapeDrawable shape in layer.Drawables.OfType<ShapeDrawable>())
        {
            if (string.Equals(shape.PlaceholderType, "title", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(shape.PlaceholderType, "ctrTitle", StringComparison.OrdinalIgnoreCase))
            {
                string t = string.Join(" ", shape.Paragraphs
                    .SelectMany(p => p.Runs)
                    .Select(r => r.Text.Trim())
                    .Where(x => !string.IsNullOrEmpty(x)));
                if (!string.IsNullOrWhiteSpace(t))
                {
                    return t.Length > 72 ? t[..72] + "…" : t;
                }
            }
        }
        return null;
    }

    private static double InferPlaceholderFontSize(string? phType) => phType switch
    {
        "ctrTitle" => 36.0,
        "title" => 30.0,
        "subTitle" => 20.0,
        "body" => 18.0,
        _ => 15.0
    };

    private static BackgroundSpec? ParseBackground(
        XElement? bgEl,
        string partPath,
        Dictionary<string, string> rels,
        ZipArchive zip,
        ThemePalette theme,
        Dictionary<string, byte[]> mediaCache)
    {
        if (bgEl is null) return null;

        XElement? bgPr = bgEl.Element(NsP + "bgPr");
        if (bgPr is not null)
        {
            FillSpec? f = ParseFill(bgPr, partPath, rels, zip, theme, mediaCache);
            if (f is not null)
            {
                return new BackgroundSpec
                {
                    SolidColor = f.SolidColor,
                    GradientColors = f.GradientColors,
                    GradientPositions = f.GradientPositions,
                    GradientAngleDeg = f.GradientAngleDeg,
                    ImageBytes = f.ImageBytes
                };
            }
        }

        XElement? bgRef = bgEl.Element(NsP + "bgRef");
        if (bgRef is not null)
        {
            SKColor? clr = ParseFirstColor(bgRef, theme);
            if (clr.HasValue)
            {
                return new BackgroundSpec { SolidColor = clr.Value };
            }
        }

        return null;
    }

    private static FillSpec? ParseFill(
        XElement? parent,
        string partPath,
        Dictionary<string, string> rels,
        ZipArchive zip,
        ThemePalette theme,
        Dictionary<string, byte[]> mediaCache)
    {
        if (parent is null) return null;
        if (parent.Element(NsA + "noFill") is not null) return null;

        if (parent.Element(NsA + "solidFill") is { } solid)
        {
            SKColor? clr = ParseFirstColor(solid, theme);
            return clr.HasValue ? new FillSpec { SolidColor = clr.Value } : null;
        }

        if (parent.Element(NsA + "gradFill") is { } grad)
        {
            var stops = grad.Element(NsA + "gsLst")?.Elements(NsA + "gs").ToList();
            if (stops is { Count: >= 2 })
            {
                var colors = new List<SKColor>(stops.Count);
                var positions = new List<float>(stops.Count);
                foreach (var gs in stops)
                {
                    colors.Add(ParseFirstColor(gs, theme) ?? SKColors.White);
                    positions.Add(ParseIntAttr(gs, "pos", 0) / 100000f);
                }
                double angle = ParseIntAttr(grad.Element(NsA + "lin"), "ang", 0) / 60000.0;
                return new FillSpec
                {
                    GradientColors = colors,
                    GradientPositions = positions,
                    GradientAngleDeg = angle
                };
            }
        }

        if (parent.Element(NsA + "blipFill") is { } blipFill)
        {
            string? embedId = blipFill.Element(NsA + "blip")?.Attribute(NsR + "embed")?.Value;
            if (!string.IsNullOrWhiteSpace(embedId) && rels.TryGetValue(embedId, out string? target))
            {
                byte[]? bytes = LoadMediaBytes(zip, ResolvePackagePath(partPath, target), mediaCache);
                if (bytes is not null)
                {
                    return new FillSpec { ImageBytes = bytes };
                }
            }
        }

        return null;
    }

    private static StrokeSpec? ParseStroke(XElement? lnEl, ThemePalette theme)
    {
        if (lnEl is null || lnEl.Element(NsA + "noFill") is not null) return null;
        SKColor? clr = ParseFirstColor(lnEl.Element(NsA + "solidFill"), theme);
        if (!clr.HasValue) return null;
        double wPt = Math.Max(0.75, ParseLongAttr(lnEl, "w", 12700L) / EmusPerPoint);
        return new StrokeSpec { Color = clr.Value, WidthPt = wPt };
    }

    private static TransformBox? ParseTransform(XElement? xfrm)
    {
        if (xfrm is null) return null;
        XElement? off = xfrm.Element(NsA + "off");
        XElement? ext = xfrm.Element(NsA + "ext");
        if (off is null || ext is null) return null;

        return new TransformBox(
            ParseLongAttr(off, "x", 0) / EmusPerPoint,
            ParseLongAttr(off, "y", 0) / EmusPerPoint,
            ParseLongAttr(ext, "cx", 0) / EmusPerPoint,
            ParseLongAttr(ext, "cy", 0) / EmusPerPoint,
            ParseIntAttr(xfrm, "rot", 0) / 60000.0,
            ParseBoolAttr(xfrm, "flipH"),
            ParseBoolAttr(xfrm, "flipV"));
    }

    private static (string Title, string Author, string Creator) ReadCoreProperties(ZipArchive zip)
    {
        XDocument? core = ReadXmlEntry(zip, "docProps/core.xml");
        if (core?.Root is null) return (string.Empty, string.Empty, string.Empty);

        XNamespace dc = "http://purl.org/dc/elements/1.1/";
        string title = core.Root.Element(dc + "title")?.Value?.Trim() ?? string.Empty;
        string author = core.Root.Element(dc + "creator")?.Value?.Trim() ?? string.Empty;

        XDocument? app = ReadXmlEntry(zip, "docProps/app.xml");
        XNamespace ep = "http://schemas.openxmlformats.org/officeDocument/2006/extended-properties";
        string creator = app?.Root?.Element(ep + "Application")?.Value?.Trim() ?? "PowerPoint";
        return (title, author, creator);
    }

    private static ThemePalette ReadTheme(ZipArchive zip)
    {
        XDocument? doc = ReadXmlEntry(zip, "ppt/theme/theme1.xml");
        if (doc?.Root is null) return ThemePalette.Default;

        var colors = new Dictionary<string, SKColor>(ThemePalette.Default.SchemeColors, StringComparer.OrdinalIgnoreCase);
        XElement? clrScheme = doc.Root.Descendants(NsA + "clrScheme").FirstOrDefault();
        if (clrScheme is not null)
        {
            foreach (XElement entry in clrScheme.Elements())
            {
                SKColor? c = ParseFirstColor(entry, ThemePalette.Default);
                if (c.HasValue)
                {
                    colors[entry.Name.LocalName] = c.Value;
                }
            }
        }

        // Standard OpenXML bg/tx aliases
        if (colors.TryGetValue("lt1", out var lt1)) colors["bg1"] = lt1;
        if (colors.TryGetValue("dk1", out var dk1)) colors["tx1"] = dk1;
        if (colors.TryGetValue("lt2", out var lt2)) colors["bg2"] = lt2;
        if (colors.TryGetValue("dk2", out var dk2)) colors["tx2"] = dk2;

        string mj = doc.Root.Descendants(NsA + "majorFont").FirstOrDefault()?.Element(NsA + "latin")?.Attribute("typeface")?.Value ?? "Segoe UI";
        string mn = doc.Root.Descendants(NsA + "minorFont").FirstOrDefault()?.Element(NsA + "latin")?.Attribute("typeface")?.Value ?? "Segoe UI";

        return new ThemePalette(colors, mj, mn);
    }

    private static SKColor? ParseFirstColor(XElement? parent, ThemePalette theme)
    {
        if (parent is null) return null;

        XElement? srgb = parent.Element(NsA + "srgbClr");
        if (srgb is not null && TryParseHexColor(srgb.Attribute("val")?.Value, out var c1))
        {
            return ApplyColorTransforms(c1, srgb);
        }

        XElement? scheme = parent.Element(NsA + "schemeClr");
        if (scheme is not null)
        {
            string? key = scheme.Attribute("val")?.Value;
            if (!string.IsNullOrWhiteSpace(key) && theme.SchemeColors.TryGetValue(key, out var sc))
            {
                return ApplyColorTransforms(sc, scheme);
            }
        }

        XElement? sys = parent.Element(NsA + "sysClr");
        if (sys is not null && TryParseHexColor(sys.Attribute("lastClr")?.Value, out var c2))
        {
            return ApplyColorTransforms(c2, sys);
        }

        XElement? prst = parent.Element(NsA + "prstClr");
        if (prst is not null)
        {
            SKColor pc = prst.Attribute("val")?.Value?.ToLowerInvariant() switch
            {
                "black" => SKColors.Black,
                "white" => SKColors.White,
                "red" => SKColors.Red,
                "blue" => SKColors.Blue,
                "green" => SKColors.Green,
                "gray" or "grey" => SKColors.Gray,
                _ => SKColors.Black
            };
            return ApplyColorTransforms(pc, prst);
        }

        return null;
    }

    private static SKColor ApplyColorTransforms(SKColor color, XElement clrEl)
    {
        float r = color.Red / 255f;
        float g = color.Green / 255f;
        float b = color.Blue / 255f;
        float a = color.Alpha / 255f;

        if (clrEl.Element(NsA + "alpha") is { } alphaEl)
        {
            a *= ParseIntAttr(alphaEl, "val", 100000) / 100000f;
        }

        // OpenXML lumMod / lumOff / satMod operate in HSL color space
        if (clrEl.Element(NsA + "lumMod") is not null ||
            clrEl.Element(NsA + "lumOff") is not null ||
            clrEl.Element(NsA + "satMod") is not null)
        {
            RgbToHsl(r, g, b, out float h, out float s, out float l);
            if (clrEl.Element(NsA + "satMod") is { } sm)
            {
                s = Math.Clamp(s * (ParseIntAttr(sm, "val", 100000) / 100000f), 0f, 1f);
            }
            if (clrEl.Element(NsA + "lumMod") is { } lm)
            {
                l *= ParseIntAttr(lm, "val", 100000) / 100000f;
            }
            if (clrEl.Element(NsA + "lumOff") is { } lo)
            {
                l += ParseIntAttr(lo, "val", 0) / 100000f;
            }
            l = Math.Clamp(l, 0f, 1f);
            HslToRgb(h, s, l, out r, out g, out b);
        }

        if (clrEl.Element(NsA + "tint") is { } tintEl)
        {
            float f = ParseIntAttr(tintEl, "val", 100000) / 100000f;
            r = r * f + (1f - f);
            g = g * f + (1f - f);
            b = b * f + (1f - f);
        }
        if (clrEl.Element(NsA + "shade") is { } shadeEl)
        {
            float f = ParseIntAttr(shadeEl, "val", 100000) / 100000f;
            r *= f; g *= f; b *= f;
        }

        return new SKColor(
            (byte)Math.Clamp(Math.Round(r * 255f), 0, 255),
            (byte)Math.Clamp(Math.Round(g * 255f), 0, 255),
            (byte)Math.Clamp(Math.Round(b * 255f), 0, 255),
            (byte)Math.Clamp(Math.Round(a * 255f), 0, 255));
    }

    private static void RgbToHsl(float r, float g, float b, out float h, out float s, out float l)
    {
        float max = Math.Max(r, Math.Max(g, b));
        float min = Math.Min(r, Math.Min(g, b));
        l = (max + min) * 0.5f;
        if (Math.Abs(max - min) < 1e-5f)
        {
            h = 0f;
            s = 0f;
            return;
        }
        float d = max - min;
        s = l > 0.5f ? d / (2f - max - min) : d / (max + min);
        if (Math.Abs(max - r) < 1e-5f) h = (g - b) / d + (g < b ? 6f : 0f);
        else if (Math.Abs(max - g) < 1e-5f) h = (b - r) / d + 2f;
        else h = (r - g) / d + 4f;
        h /= 6f;
    }

    private static void HslToRgb(float h, float s, float l, out float r, out float g, out float b)
    {
        if (s <= 1e-5f)
        {
            r = g = b = l;
            return;
        }
        float q = l < 0.5f ? l * (1f + s) : l + s - l * s;
        float p = 2f * l - q;
        r = HueToRgb(p, q, h + 1f / 3f);
        g = HueToRgb(p, q, h);
        b = HueToRgb(p, q, h - 1f / 3f);

        static float HueToRgb(float p, float q, float t)
        {
            if (t < 0f) t += 1f;
            if (t > 1f) t -= 1f;
            if (t < 1f / 6f) return p + (q - p) * 6f * t;
            if (t < 0.5f) return q;
            if (t < 2f / 3f) return p + (q - p) * (2f / 3f - t) * 6f;
            return p;
        }
    }

    private static bool TryParseHexColor(string? hex, out SKColor color)
    {
        color = SKColors.Black;
        if (string.IsNullOrWhiteSpace(hex) || hex.Length < 6) return false;
        if (byte.TryParse(hex.AsSpan(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte r) &&
            byte.TryParse(hex.AsSpan(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte g) &&
            byte.TryParse(hex.AsSpan(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
        {
            color = new SKColor(r, g, b);
            return true;
        }
        return false;
    }

    private static SKShader CreateGradientShader(
        SKRect rect,
        IReadOnlyList<SKColor> colors,
        IReadOnlyList<float>? positions,
        double angleDeg)
    {
        double rad = angleDeg * Math.PI / 180.0;
        float dx = (float)Math.Cos(rad) * rect.Width * 0.5f;
        float dy = (float)Math.Sin(rad) * rect.Height * 0.5f;
        var p0 = new SKPoint(rect.MidX - dx, rect.MidY - dy);
        var p1 = new SKPoint(rect.MidX + dx, rect.MidY + dy);
        return SKShader.CreateLinearGradient(p0, p1, colors.ToArray(), positions?.ToArray(), SKShaderTileMode.Clamp);
    }

    private static readonly SKSamplingOptions HighSampling = new(SKFilterMode.Linear, SKMipmapMode.Linear);

    private static SKFont CreateSkFont(TextRunSpec run)
    {
        SKFontStyleWeight weight = run.Bold ? SKFontStyleWeight.Bold : SKFontStyleWeight.Normal;
        SKFontStyleSlant slant = run.Italic ? SKFontStyleSlant.Italic : SKFontStyleSlant.Upright;

        var typeface = SKTypeface.FromFamilyName(
            string.IsNullOrWhiteSpace(run.FontFamily) ? "Segoe UI" : run.FontFamily,
            weight,
            SKFontStyleWidth.Normal,
            slant) ?? SKTypeface.Default;

        return new SKFont(typeface, (float)run.FontSizePt)
        {
            Subpixel = true
        };
    }

    private static SKPaint CreateFillPaint(TextRunSpec run) => new()
    {
        IsAntialias = true,
        Color = run.Color
    };

    private static IEnumerable<string> SplitWordsKeepingSpaces(string text)
    {
        int i = 0;
        while (i < text.Length)
        {
            if (text[i] == '\n')
            {
                yield return "\n";
                i++;
                continue;
            }
            bool space = char.IsWhiteSpace(text[i]);
            int start = i;
            while (i < text.Length && text[i] != '\n' && char.IsWhiteSpace(text[i]) == space)
            {
                i++;
            }
            yield return text[start..i];
        }
    }

    private static SKBitmap ApplyRotationIfNeeded(SKBitmap src, int rotationDegrees)
    {
        int norm = ((rotationDegrees % 360) + 360) % 360;
        if (norm == 0) return src.Copy();

        int dstW = (norm == 90 || norm == 270) ? src.Height : src.Width;
        int dstH = (norm == 90 || norm == 270) ? src.Width : src.Height;
        var rotated = new SKBitmap(dstW, dstH, src.ColorType, src.AlphaType);
        using var canvas = new SKCanvas(rotated);
        canvas.Translate(dstW * 0.5f, dstH * 0.5f);
        canvas.RotateDegrees(norm);
        canvas.Translate(-src.Width * 0.5f, -src.Height * 0.5f);
        using var skImg = SKImage.FromBitmap(src);
        canvas.DrawImage(skImg, 0, 0, HighSampling);
        return rotated;
    }

    private static byte[]? LoadMediaBytes(ZipArchive zip, string entryPath, Dictionary<string, byte[]> cache)
    {
        if (cache.TryGetValue(entryPath, out var cached)) return cached;
        ZipArchiveEntry? entry = FindZipEntry(zip, entryPath);
        if (entry is null) return null;

        using Stream stream = entry.Open();
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        byte[] bytes = ms.ToArray();
        cache[entryPath] = bytes;
        return bytes;
    }

    private static XDocument? ReadXmlEntry(ZipArchive zip, string entryPath)
    {
        ZipArchiveEntry? entry = FindZipEntry(zip, entryPath);
        if (entry is null) return null;
        try
        {
            using Stream s = entry.Open();
            return XDocument.Load(s);
        }
        catch
        {
            return null;
        }
    }

    private static ZipArchiveEntry? FindZipEntry(ZipArchive zip, string path)
    {
        string normalized = NormalizeZipPath(path);
        return zip.Entries.FirstOrDefault(e =>
            string.Equals(NormalizeZipPath(e.FullName), normalized, StringComparison.OrdinalIgnoreCase));
    }

    private static Dictionary<string, string> ReadRels(ZipArchive zip, string relsPath)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        XDocument? doc = ReadXmlEntry(zip, relsPath);
        if (doc?.Root is null) return map;

        foreach (XElement rel in doc.Root.Elements(NsRel + "Relationship"))
        {
            string? id = rel.Attribute("Id")?.Value;
            string? target = rel.Attribute("Target")?.Value;
            if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(target))
            {
                map[id] = target;
            }
        }
        return map;
    }

    private static string? FindRelTargetByTypeFragment(
        Dictionary<string, string> rels,
        ZipArchive zip,
        string sourcePart,
        string typeFragment)
    {
        XDocument? doc = ReadXmlEntry(zip, ToRelsPath(sourcePart));
        if (doc?.Root is null) return null;

        foreach (XElement rel in doc.Root.Elements(NsRel + "Relationship"))
        {
            string? type = rel.Attribute("Type")?.Value;
            string? target = rel.Attribute("Target")?.Value;
            if (!string.IsNullOrWhiteSpace(type) &&
                type.Contains(typeFragment, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(target))
            {
                return ResolvePackagePath(sourcePart, target);
            }
        }
        return null;
    }

    private static string? FindAnyRelTargetEndingWith(Dictionary<string, string> rels, string sourcePart, string folderHint)
    {
        foreach (string target in rels.Values)
        {
            if (target.Contains(folderHint, StringComparison.OrdinalIgnoreCase))
            {
                return ResolvePackagePath(sourcePart, target);
            }
        }
        return null;
    }

    private static string ToRelsPath(string partPath)
    {
        string normalized = NormalizeZipPath(partPath);
        int idx = normalized.LastIndexOf('/');
        if (idx < 0) return $"_rels/{normalized}.rels";
        return $"{normalized[..idx]}/_rels/{normalized[(idx + 1)..]}.rels";
    }

    private static string ResolvePackagePath(string sourcePart, string relativeTarget)
    {
        string target = relativeTarget.Replace('\\', '/');
        if (target.StartsWith('/')) return target.TrimStart('/');

        string baseDir = NormalizeZipPath(sourcePart);
        int lastSlash = baseDir.LastIndexOf('/');
        var segments = (lastSlash > 0 ? baseDir[..lastSlash].Split('/', StringSplitOptions.RemoveEmptyEntries) : []).ToList();

        foreach (string part in target.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (part == "..")
            {
                if (segments.Count > 0) segments.RemoveAt(segments.Count - 1);
            }
            else
            {
                segments.Add(part);
            }
        }
        return string.Join('/', segments);
    }

    private static string NormalizeZipPath(string p) => p.Replace('\\', '/').TrimStart('/');

    private static int ExtractTrailingNumber(string path)
    {
        string name = Path.GetFileNameWithoutExtension(path);
        var digits = new string(name.Reverse().TakeWhile(char.IsDigit).Reverse().ToArray());
        return int.TryParse(digits, out int n) ? n : int.MaxValue;
    }

    private static long ParseLongAttr(XElement? el, string attr, long fallback) =>
        el?.Attribute(attr)?.Value is { } v && long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out long res)
            ? res
            : fallback;

    private static int ParseIntAttr(XElement? el, string attr, int fallback) =>
        el?.Attribute(attr)?.Value is { } v && int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out int res)
            ? res
            : fallback;

    private static bool ParseBoolAttr(XElement? el, string attr) =>
        el?.Attribute(attr)?.Value is { } v && (v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase));

    // ---------- Internal Presentation Model ----------

    private sealed class CachedPresentation
    {
        public required string FilePath { get; init; }
        public required DateTime LastWriteUtc { get; init; }
        public required string Title { get; init; }
        public string Author { get; init; } = string.Empty;
        public string Creator { get; init; } = "PowerPoint";
        public required string FormatBadge { get; init; }
        public required PdfPageSize SlideSize { get; init; }
        public required List<SlideData> Slides { get; init; }
        public required List<PdfBookmarkItem> Bookmarks { get; init; }
        public required ThemePalette Theme { get; init; }
        public required Dictionary<string, byte[]> MediaCache { get; init; }
    }

    private sealed class ThemePalette(Dictionary<string, SKColor> schemeColors, string majorFont, string minorFont)
    {
        public static ThemePalette Default { get; } = new(
            new Dictionary<string, SKColor>(StringComparer.OrdinalIgnoreCase)
            {
                ["dk1"] = SKColors.Black,
                ["lt1"] = SKColors.White,
                ["dk2"] = new SKColor(0x1F, 0x29, 0x37),
                ["lt2"] = new SKColor(0xE2, 0xE8, 0xF0),
                ["accent1"] = new SKColor(0x3B, 0x82, 0xF6),
                ["accent2"] = new SKColor(0xF9, 0x73, 0x16),
                ["accent3"] = new SKColor(0x64, 0x74, 0x8B),
                ["accent4"] = new SKColor(0xEA, 0xB3, 0x08),
                ["accent5"] = new SKColor(0x06, 0xB6, 0xD4),
                ["accent6"] = new SKColor(0x22, 0xC5, 0x5E),
                ["hlink"] = new SKColor(0x25, 0x63, 0xEB),
                ["bg1"] = SKColors.White,
                ["tx1"] = SKColors.Black,
                ["bg2"] = new SKColor(0xE2, 0xE8, 0xF0),
                ["tx2"] = new SKColor(0x1F, 0x29, 0x37)
            },
            "Segoe UI",
            "Segoe UI");

        public Dictionary<string, SKColor> SchemeColors { get; } = schemeColors;
        public string MajorFont { get; } = majorFont;
        public string MinorFont { get; } = minorFont;
        public SKColor Dark1 => SchemeColors.TryGetValue("dk1", out var c) ? c : SKColors.Black;
        public SKColor Dark2 => SchemeColors.TryGetValue("dk2", out var c) ? c : new SKColor(0x33, 0x41, 0x55);
        public SKColor ResolvedText1 => SchemeColors.TryGetValue("tx1", out var c) ? c : Dark1;
        public SKColor Accent1 => SchemeColors.TryGetValue("accent1", out var c) ? c : new SKColor(0x3B, 0x82, 0xF6);

        public ThemePalette ApplyLayerColorMap(XElement layerRoot)
        {
            XElement? mapEl = layerRoot.Element(NsP + "clrMap")
                ?? layerRoot.Element(NsP + "clrMapOvr")?.Element(NsA + "overrideClrMapping");

            if (mapEl is null || !mapEl.HasAttributes)
            {
                return this;
            }

            var updated = new Dictionary<string, SKColor>(SchemeColors, StringComparer.OrdinalIgnoreCase);
            foreach (XAttribute attr in mapEl.Attributes())
            {
                if (SchemeColors.TryGetValue(attr.Value, out var targetColor))
                {
                    updated[attr.Name.LocalName] = targetColor;
                }
            }
            return new ThemePalette(updated, MajorFont, MinorFont);
        }
    }

    private sealed class SlideLayer
    {
        public ThemePalette EffectiveTheme { get; init; } = ThemePalette.Default;
        public bool ShowMasterShapes { get; init; } = true;
        public BackgroundSpec? Background { get; init; }
        public List<SlideDrawable> Drawables { get; init; } = [];
        public List<PlaceholderSlot> Placeholders { get; init; } = [];

        public PlaceholderSlot? FindPlaceholder(string? type, string? idx)
        {
            if (!string.IsNullOrWhiteSpace(idx))
            {
                var byIdx = Placeholders.FirstOrDefault(p => string.Equals(p.Idx, idx, StringComparison.OrdinalIgnoreCase));
                if (byIdx is not null) return byIdx;
            }
            if (!string.IsNullOrWhiteSpace(type))
            {
                var byType = Placeholders.FirstOrDefault(p => string.Equals(p.Type, type, StringComparison.OrdinalIgnoreCase));
                if (byType is not null) return byType;
            }
            return null;
        }
    }

    private sealed class PlaceholderSlot
    {
        public string? Type { get; init; }
        public string? Idx { get; init; }
        public TransformBox? Transform { get; init; }
        public double DefaultFontSizePt { get; init; } = 18.0;
    }

    private sealed record TransformBox(
        double XPt,
        double YPt,
        double WPt,
        double HPt,
        double RotationDeg,
        bool FlipH,
        bool FlipV);

    private sealed class SlideData
    {
        public required int SlideNumber { get; init; }
        public required string Title { get; init; }
        public required BackgroundSpec Background { get; init; }
        public required List<SlideDrawable> Drawables { get; init; }
        public required List<PdfWordBox> Words { get; init; }
        public required string PlainText { get; init; }
    }

    private sealed class BackgroundSpec
    {
        public SKColor? SolidColor { get; init; }
        public List<SKColor>? GradientColors { get; init; }
        public List<float>? GradientPositions { get; init; }
        public double GradientAngleDeg { get; init; }
        public byte[]? ImageBytes { get; init; }
    }

    private sealed class FillSpec
    {
        public SKColor? SolidColor { get; init; }
        public List<SKColor>? GradientColors { get; init; }
        public List<float>? GradientPositions { get; init; }
        public double GradientAngleDeg { get; init; }
        public byte[]? ImageBytes { get; init; }
    }

    private sealed class StrokeSpec
    {
        public required SKColor Color { get; init; }
        public required double WidthPt { get; init; }
    }

    private abstract class SlideDrawable
    {
        public bool IsPlaceholder { get; init; }
        public double XPt { get; init; }
        public double YPt { get; init; }
        public double WPt { get; init; }
        public double HPt { get; init; }
    }

    private sealed class ShapeDrawable : SlideDrawable
    {
        public string? PlaceholderType { get; init; }
        public double RotationDeg { get; init; }
        public bool FlipH { get; init; }
        public bool FlipV { get; init; }
        public string Geometry { get; init; } = "rect";
        public FillSpec? Fill { get; init; }
        public StrokeSpec? Stroke { get; init; }
        public List<TextParagraphSpec> Paragraphs { get; init; } = [];
        public string VerticalAnchor { get; init; } = "t";
        public float PadLeft { get; init; } = 8f;
        public float PadTop { get; init; } = 5f;
        public float PadRight { get; init; } = 8f;
        public float PadBottom { get; init; } = 5f;
    }

    private sealed class ImageDrawable : SlideDrawable
    {
        public double RotationDeg { get; init; }
        public bool FlipH { get; init; }
        public bool FlipV { get; init; }
        public double CropL { get; init; }
        public double CropT { get; init; }
        public double CropR { get; init; }
        public double CropB { get; init; }
        public byte Alpha { get; init; } = 255;
        public required byte[] ImageBytes { get; init; }
        public StrokeSpec? Stroke { get; init; }
    }

    private sealed class TableDrawable : SlideDrawable
    {
        public required List<double> ColumnWidthsPt { get; init; }
        public required List<double> RowHeightsPt { get; init; }
        public required List<List<TableCellSpec>> Rows { get; init; }
        public required SKColor BorderColor { get; init; }
    }

    private sealed class TableCellSpec
    {
        public int ColumnIndex { get; init; }
        public int GridSpan { get; init; } = 1;
        public int RowSpan { get; init; } = 1;
        public bool IsMergedContinuation { get; init; }
        public SKColor? Background { get; init; }
        public List<TextParagraphSpec> Paragraphs { get; init; } = [];
    }

    private sealed class TextParagraphSpec
    {
        public string Alignment { get; init; } = "l";
        public double IndentPt { get; init; }
        public double LineSpacingMult { get; init; } = 1.18;
        public string? BulletPrefix { get; init; }
        public List<TextRunSpec> Runs { get; init; } = [];
        public double DefaultFontSizePt { get; init; } = 16.0;
        public SKColor DefaultColor { get; init; } = SKColors.Black;
    }

    private sealed record TextRunSpec
    {
        public required string Text { get; init; }
        public double FontSizePt { get; init; } = 16.0;
        public bool Bold { get; set; }
        public bool Italic { get; init; }
        public bool Underline { get; init; }
        public SKColor Color { get; init; } = SKColors.Black;
        public string? FontFamily { get; init; }
    }

    private sealed record RenderedSegment(string Text, TextRunSpec Run, float Width);
    private sealed record RenderedLine(string Alignment, float LeftOffset, List<RenderedSegment> Segments);
}
