namespace HintServiceMeow.Core.Utilities.Parser
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Runtime.CompilerServices;
    using System.Text;
    using System.Threading;
    using HintServiceMeow.Core.Enum;
    using HintServiceMeow.Core.Interface;
    using HintServiceMeow.Core.Models;
    using HintServiceMeow.Core.Models.Hints;
    using HintServiceMeow.Core.Models.Parser;
    using HintServiceMeow.Core.Utilities.Pools;
    using HintServiceMeow.Core.Utilities.Tools;

    /// <summary>
    /// Used to parse AbstractHint to rich text message.
    /// Features lock-free shared caches, per-static-hint incremental fragment caching (with 2-hit admission),
    /// and whole-message caching for zero-cost periodic keepalive refreshes.
    /// </summary>
    internal class HintParser : IHintParser
    {
        private const string PlaceholderTop = "<line-height=0><voffset=9999>P</voffset>";
        private const string PlaceholderBottom = "<line-height=0><voffset=-9999>P</voffset>";
        private const int MaxBitsetGridCells = 65536;
        private const int MaxWholeMessageCacheHints = 128;

        private static readonly DynamicHintPriorityComparer PriorityComparer = new();
        private static readonly ConcurrentReadCache<string, string> IllegalTagCache = new(512, StringComparer.Ordinal);
        private static readonly bool IsDotDecimalCulture = CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator == ".";

        [ThreadStatic]
        private static ParserScratch? threadScratch;

        private readonly ICoordinateTools coordinateTool;
        private readonly IPool<StringBuilder> stringBuilderPool;
        private readonly IPool<RichTextParser> richTextParserPool;
        private readonly IPool<Hint> hintPool;
        private readonly bool useFastCoordinatePath;
        private readonly bool canUseWholeMessageCache;
        private readonly bool useThreadLocalPools;

        private ICache<Guid, ValueTuple<float, float>>? dynamicHintPositionCache;

        // Reusable zero-allocation whole-message cache guarded by non-blocking try-lock
        private int wholeCacheBusy;
        private HintCollection? cachedCollection;
        private long cachedCollectionVersion = -1;
        private IReadOnlyList<IReadOnlyList<AbstractHint>>? cachedGroupsSnapshot;
        private CultureInfo? cachedCulture;
        private HintStateRecord[]? cachedRecords;
        private int cachedRecordCount;
        private string? cachedMessage;

        public HintParser(
            ICache<Guid, ValueTuple<float, float>>? dynamicHintPositionCache = null,
            ICoordinateTools? coordinateTool = null,
            IPool<StringBuilder>? stringBuilderPool = null,
            IPool<RichTextParser>? richTextParserPool = null,
            IPool<Hint>? hintPool = null)
        {
            this.dynamicHintPositionCache = dynamicHintPositionCache;
            this.coordinateTool = coordinateTool ?? DefaultCoordinateTools.Instance;
            this.useFastCoordinatePath = coordinateTool is null;
            this.canUseWholeMessageCache = coordinateTool is null && dynamicHintPositionCache is null;
            this.useThreadLocalPools = stringBuilderPool is null && richTextParserPool is null && hintPool is null;
            this.stringBuilderPool = stringBuilderPool ?? StringBuilderPool.Instance;
            this.richTextParserPool = richTextParserPool ?? RichTextParserPool.Instance;
            this.hintPool = hintPool ?? HintPool.Instance;
        }

        public string ParseToMessage(HintCollection collection)
        {
            IReadOnlyList<IReadOnlyList<AbstractHint>> allGroups = collection.AllGroups;
            long colVersion = collection.Version;
            CultureInfo currentCulture = CultureInfo.CurrentCulture;

            // Zero-allocation fast path for unchanged displays (e.g., 5s periodic keepalive refresh)
            bool acquiredWholeCache = canUseWholeMessageCache && Interlocked.CompareExchange(ref wholeCacheBusy, 1, 0) == 0;
            if (acquiredWholeCache)
            {
                if (cachedMessage is not null
                    && ReferenceEquals(cachedCollection, collection)
                    && cachedCollectionVersion == colVersion
                    && ReferenceEquals(cachedGroupsSnapshot, allGroups)
                    && ReferenceEquals(cachedCulture, currentCulture)
                    && MatchesCachedHintsLocked(allGroups))
                {
                    string hit = cachedMessage;
                    Volatile.Write(ref wholeCacheBusy, 0);
                    return hit;
                }
            }

            ParserScratch scratch = threadScratch ??= new ParserScratch();
            RichTextParser sharedRichTextParser = useThreadLocalPools ? scratch.LocalRichTextParser : richTextParserPool.Rent();
            StringBuilder messageBuilder = useThreadLocalPools ? scratch.LocalMessageBuilder : stringBuilderPool.Rent();
            if (useThreadLocalPools)
                messageBuilder.Clear();

            try
            {
                int groupCount = allGroups.Count;
                bool hasDynamicHints = false;
                bool trackWholeMessage = acquiredWholeCache;
                List<HintStateRecord> snapshotRecords = scratch.SnapshotRecords;

                // Single quick scan: detect visible DynamicHints and record pre-parse state versions for whole-message cache
                for (int i = 0; i < groupCount; i++)
                {
                    IReadOnlyList<AbstractHint> group = allGroups[i];
                    int count = group.Count;
                    for (int j = 0; j < count; j++)
                    {
                        AbstractHint? h = group[j];
                        if (h is null)
                            continue;

                        if (trackWholeMessage)
                        {
                            Type t = h.GetType();
                            if ((t == typeof(Hint) || t == typeof(DynamicHint)) && snapshotRecords.Count < MaxWholeMessageCacheHints)
                            {
                                long ver = h.StateVersion;
                                bool isHidden = h.Hide;
                                string? textRef = h.Content.GetText();
                                snapshotRecords.Add(new HintStateRecord(PackVersionAndHide(ver, isHidden), textRef));
                                if (!isHidden && t == typeof(DynamicHint))
                                    hasDynamicHints = true;
                            }
                            else
                            {
                                trackWholeMessage = false;
                                snapshotRecords.Clear();
                                if (!hasDynamicHints && h is DynamicHint { Hide: false })
                                    hasDynamicHints = true;
                            }
                        }
                        else if (!hasDynamicHints && h is DynamicHint { Hide: false })
                        {
                            hasDynamicHints = true;
                        }
                    }
                }

                List<TextArea> dynamicHintColliders = scratch.DynamicHintColliders;
                List<HintRenderEntry> orderedHintGroups = scratch.OrderedHintGroups;
                List<HintRenderEntry> sortBuffer = scratch.SortBuffer;
                List<DynamicHint> dynamicHints = scratch.DynamicHints;

                // Only pre-build static hint colliders when dynamic hints exist
                if (hasDynamicHints)
                {
                    for (int i = 0; i < groupCount; i++)
                    {
                        IReadOnlyList<AbstractHint> group = allGroups[i];
                        int count = group.Count;
                        for (int j = 0; j < count; j++)
                        {
                            if (group[j] is Hint { Hide: false } hint)
                            {
                                string? rawText = hint.Content.GetText();
                                if (!string.IsNullOrEmpty(rawText))
                                    dynamicHintColliders.Add(ParseToArea(hint, rawText!, sharedRichTextParser, currentCulture));
                            }
                        }
                    }
                }

                for (int i = 0; i < groupCount; i++)
                {
                    IReadOnlyList<AbstractHint> group = allGroups[i];
                    int count = group.Count;
                    if (count == 0)
                        continue; // Don't add empty group

                    for (int j = 0; j < count; j++)
                    {
                        AbstractHint? item = group[j];
                        if (item is null || item.Hide)
                            continue;

                        string? rawText = item.Content.GetText();
                        if (string.IsNullOrEmpty(rawText))
                            continue;

                        if (item is Hint s)
                        {
                            sortBuffer.Add(CreateRenderEntry(s, rawText!, sharedRichTextParser, scratch, currentCulture));
                        }
                        else if (item is DynamicHint d)
                        {
                            dynamicHints.Add(d);
                        }
                    }

                    // Convert Dynamic Hints
                    if (dynamicHints.Count > 0)
                    {
                        if (dynamicHints.Count > 1)
                            dynamicHints.Sort(PriorityComparer);

                        for (int j = 0; j < dynamicHints.Count; j++)
                        {
                            DynamicHint dh = dynamicHints[j];
                            string? rawText = dh.Content.GetText();
                            if (string.IsNullOrEmpty(rawText))
                                continue;

                            Hint? handledDH = ParseToHint(dh, rawText!, dynamicHintColliders, sharedRichTextParser, scratch, out float dhWidth, out float dhHeight, out LineMetric[]? dhRawMetrics);
                            if (handledDH is null)
                                continue;

                            float xCoord = handledDH.XCoordinate;
                            float yBottom = handledDH.YCoordinate; // DynamicHint -> Hint uses HintVerticalAlign.Bottom & HintAlignment.Center

                            dynamicHintColliders.Add(new TextArea
                            {
                                Top = yBottom - dhHeight,
                                Bottom = yBottom,
                                Left = xCoord - (dhWidth * 0.5f),
                                Right = xCoord + (dhWidth * 0.5f),
                            });

                            float yTop = useFastCoordinatePath
                                ? yBottom - dhHeight
                                : coordinateTool.GetYCoordinate(handledDH, HintVerticalAlign.Top);

                            float sortY = useFastCoordinatePath
                                ? yBottom
                                : coordinateTool.GetYCoordinate(handledDH, HintVerticalAlign.Bottom);

                            sortBuffer.Add(new HintRenderEntry(handledDH, rawText!, sortY, yTop, dhRawMetrics, null));
                        }
                    }

                    // Sort and add to ordered hint groups
                    if (sortBuffer.Count > 1)
                        sortBuffer.Sort();

                    for (int j = 0; j < sortBuffer.Count; j++)
                    {
                        orderedHintGroups.Add(sortBuffer[j]);
                    }

                    orderedHintGroups.Add(default); // Sentinel (Hint == null) to separate groups

                    // Reset buffers for next group
                    dynamicHints.Clear();
                    sortBuffer.Clear();
                }

                messageBuilder.AppendLine(PlaceholderTop); // Place Holder

                for (int i = 0; i < orderedHintGroups.Count; i++)
                {
                    HintRenderEntry entry = orderedHintGroups[i];
                    if (entry.Hint is null)
                    {
                        messageBuilder.AppendLine("</align></size></b></i>"); // Make sure one group will not affect another group
                        continue;
                    }

                    if (entry.CachedFragment is not null)
                    {
                        messageBuilder.Append(entry.CachedFragment.FormattedRichText);
                        continue;
                    }

                    ParseToRichText(in entry, messageBuilder, sharedRichTextParser);
                }

                messageBuilder.AppendLine(PlaceholderBottom); // Place Holder

                string finalMessage = messageBuilder.ToString();

                // Update reusable whole-message cache in-place with ZERO allocation
                if (trackWholeMessage && collection.Version == colVersion)
                {
                    UpdateWholeMessageCacheLocked(collection, colVersion, allGroups, currentCulture, snapshotRecords, finalMessage);
                }
                else if (acquiredWholeCache)
                {
                    cachedMessage = null;
                }

                return finalMessage;
            }
            finally
            {
                if (acquiredWholeCache)
                    Volatile.Write(ref wholeCacheBusy, 0);

                scratch.SnapshotRecords.Clear();
                scratch.OrderedHintGroups.Clear();
                scratch.DynamicHintColliders.Clear();
                scratch.SortBuffer.Clear();
                scratch.DynamicHints.Clear();

                List<Hint> rentedHints = scratch.RentedHints;
                if (useThreadLocalPools)
                {
                    for (int i = 0; i < rentedHints.Count; i++)
                        scratch.ReturnLocalHint(rentedHints[i]);
                }
                else
                {
                    for (int i = 0; i < rentedHints.Count; i++)
                        hintPool.Return(rentedHints[i]);
                }

                rentedHints.Clear();

                if (useThreadLocalPools)
                {
                    if (messageBuilder.Capacity > 65536)
                        scratch.ResetLocalMessageBuilder();
                    else
                        messageBuilder.Clear();
                }
                else
                {
                    richTextParserPool.Return(sharedRichTextParser);
                    stringBuilderPool.Return(messageBuilder);
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static long PackVersionAndHide(long stateVersion, bool hide) => (stateVersion << 1) | (hide ? 1L : 0L);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool HasAnyCollision(List<TextArea> colliders, float left, float right, float top, float bottom, ref int lastHit)
        {
            int count = colliders.Count;
            if (count == 0)
                return false;

            if ((uint)lastHit < (uint)count)
            {
                TextArea c = colliders[lastHit];
                if (!(left >= c.Right || c.Left >= right || top >= c.Bottom || c.Top >= bottom))
                    return true;
            }

            for (int i = 0; i < count; i++)
            {
                if (i == lastHit)
                    continue;

                TextArea c = colliders[i];
                if (!(left >= c.Right || c.Left >= right || top >= c.Bottom || c.Top >= bottom))
                {
                    lastHit = i;
                    return true;
                }
            }

            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool StartsWithIgnoreCaseLowerLiteral(string str, int startIndex, string lowerPrefix)
        {
            int len = lowerPrefix.Length;
            if (startIndex + len > str.Length)
                return false;

            for (int i = 0; i < len; i++)
            {
                char c1 = str[startIndex + i];
                if (c1 >= 'A' && c1 <= 'Z')
                    c1 = (char)(c1 | 0x20);

                if (c1 != lowerPrefix[i])
                    return false;
            }

            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static long PackOffset(int dx, int dy) => ((long)dx << 32) | (uint)dy;

        private static void AppendFormattedLines(
            StringBuilder sb,
            LineMetric[] lineList,
            int fontSize,
            float lineHeight,
            float xCoordinate,
            float yTop,
            HintAlignment alignment)
        {
            int lineCount = lineList.Length;
            if (lineCount == 0)
                return;

            // Get the bottom y coordinate of first line
            float vOffset =
                700f
                - yTop // Start at the top of the first line
                + lineHeight; // Add extra line height on top of the first line so that the line height will not be calculated for the first line

            // Add default size/alignment without boxing
            sb.Append("<size=").Append(fontSize).Append('>');
            if (alignment == HintAlignment.Left)
                sb.Append("<align=left>");
            else if (alignment == HintAlignment.Right)
                sb.Append("<align=right>");

            for (int i = 0; i < lineCount; i++)
            {
                LineMetric line = lineList[i];
                vOffset -= line.Height + lineHeight; // Move y coordinate to the bottom of the line

                if (string.IsNullOrEmpty(line.RawText))
                    continue;

                if (xCoordinate != 0f)
                {
                    sb.Append("<pos=");
                    AppendFloatRounded1(sb, xCoordinate);
                    sb.Append('>');
                }

                sb.Append("<line-height=0>"); // Make sure each line will not affect each other's position
                if (vOffset != 0f)
                {
                    sb.Append("<voffset=");
                    AppendFloatRounded1(sb, vOffset);
                    sb.Append('>');
                }

                sb.Append(line.RawText); // Content

                if (vOffset != 0f)
                    sb.Append("</voffset>"); // End Y coordinate
                sb.AppendLine(); // Break line
            }

            // End default alignment/size
            if (alignment != HintAlignment.Center)
                sb.Append("</align>");
            sb.Append("</size>");
        }

        private static void AppendFloatRounded1(StringBuilder sb, float value)
        {
            if (IsDotDecimalCulture && !float.IsNaN(value) && !float.IsInfinity(value) && value > -1e6f && value < 1e6f)
            {
                // Exact fast path for integer values (majority of coordinates)
                int intVal = (int)value;
                if (intVal == value)
                {
                    sb.Append(intVal);
                    return;
                }

                // Single-precision scaling preserves IEEE-754 float 7-digit decimal rounding semantics;
                // fall back to AppendFormat only within a narrow band around half-tenth boundaries.
                float scaledFloat = value * 10f;
                float absScaled = scaledFloat < 0f ? -scaledFloat : scaledFloat;
                float frac = absScaled - (long)absScaled;

                if (frac < 0.499f || frac > 0.501f)
                {
                    long tenths = (long)Math.Round((double)scaledFloat, MidpointRounding.AwayFromZero);
                    if (tenths == 0)
                    {
                        sb.Append('0');
                        return;
                    }

                    if (tenths < 0)
                    {
                        sb.Append('-');
                        tenths = -tenths;
                    }

                    long whole = tenths / 10;
                    long digit = tenths - (whole * 10);
                    sb.Append(whole);
                    if (digit != 0)
                    {
                        sb.Append('.');
                        sb.Append((char)('0' + digit));
                    }

                    return;
                }
            }

            sb.AppendFormat("{0:0.#}", value);
        }

        private ICache<Guid, ValueTuple<float, float>> GetOrCreatePositionCache()
        {
            return dynamicHintPositionCache ?? LazyInitializer.EnsureInitialized(
                ref dynamicHintPositionCache,
                static () => new Cache<Guid, ValueTuple<float, float>>(500))!;
        }

        private CachedHintFragment BuildAndCacheFragment(
            Hint hint,
            string rawText,
            int fontSize,
            float lineHeight,
            float xCoord,
            float yCoord,
            HintAlignment alignment,
            HintVerticalAlign yAlign,
            CultureInfo culture,
            LineMetric[] rawMetrics,
            float width,
            float height,
            float yBottom,
            float yTop,
            RichTextParser sharedParser,
            ParserScratch scratch)
        {
            float xAligned = CoordinateTools.ComputeXCoordinateWithAlignment(xCoord, width, alignment);
            TextArea area = new()
            {
                Top = yBottom - height,
                Bottom = yBottom,
                Left = xAligned - (width * 0.5f),
                Right = xAligned + (width * 0.5f),
            };

            string cleanText = RemoveIllegalTags(rawText);
            LineMetric[] cleanMetrics = ReferenceEquals(cleanText, rawText)
                ? rawMetrics
                : sharedParser.ParseMetricsReadOnly(cleanText, fontSize);

            string formatted;
            if (cleanMetrics.Length == 0)
            {
                formatted = string.Empty;
            }
            else
            {
                StringBuilder fb = scratch.FragmentBuilder;
                fb.Clear();
                AppendFormattedLines(fb, cleanMetrics, fontSize, lineHeight, xCoord, yTop, alignment);
                formatted = fb.ToString();
                fb.Clear();
            }

            CachedHintFragment fragment = new(
                rawText,
                fontSize,
                lineHeight,
                xCoord,
                yCoord,
                alignment,
                yAlign,
                culture,
                yBottom,
                yTop,
                area,
                formatted);

            hint.SetCachedFragment(fragment);
            return fragment;
        }

        private HintRenderEntry CreateRenderEntry(Hint hint, string rawText, RichTextParser sharedParser, ParserScratch scratch, CultureInfo currentCulture)
        {
            if (useFastCoordinatePath)
            {
                int fontSize = hint.FontSize;
                float lineHeight = hint.LineHeight;
                float xCoord = hint.XCoordinate;
                float yCoord = hint.YCoordinate;
                HintAlignment alignment = hint.Alignment;
                HintVerticalAlign yAlign = hint.YCoordinateAlign;

                CachedHintFragment? cached = hint.GetCachedFragment();
                if (cached is not null && cached.Matches(rawText, fontSize, lineHeight, xCoord, yCoord, alignment, yAlign, currentCulture))
                {
                    return new HintRenderEntry(hint, rawText, cached.YBottom, cached.YTop, null, cached);
                }

                LineMetric[] metrics = sharedParser.ParseMetricsReadOnly(rawText, fontSize);
                CoordinateTools.ComputeDimensions(metrics, lineHeight, out float width, out float textHeight);

                float yBottom = CoordinateTools.ComputeYCoordinate(yCoord, textHeight, yAlign, HintVerticalAlign.Bottom);
                float yTop = CoordinateTools.ComputeYCoordinate(yCoord, textHeight, yAlign, HintVerticalAlign.Top);

                // Two-hit admission: promote stable static hints to fragment cache, skip extra alloc for every-frame live hints
                if (hint.ShouldPromoteRenderCache(rawText))
                {
                    CachedHintFragment fragment = BuildAndCacheFragment(
                        hint,
                        rawText,
                        fontSize,
                        lineHeight,
                        xCoord,
                        yCoord,
                        alignment,
                        yAlign,
                        currentCulture,
                        metrics,
                        width,
                        textHeight,
                        yBottom,
                        yTop,
                        sharedParser,
                        scratch);

                    return new HintRenderEntry(hint, rawText, yBottom, yTop, null, fragment);
                }

                return new HintRenderEntry(hint, rawText, yBottom, yTop, metrics, null);
            }
            else
            {
                float yBottom = coordinateTool.GetYCoordinate(hint, HintVerticalAlign.Bottom);
                float yTop = coordinateTool.GetYCoordinate(hint, HintVerticalAlign.Top);
                return new HintRenderEntry(hint, rawText, yBottom, yTop, null, null);
            }
        }

        private TextArea ParseToArea(Hint hint, string rawText, RichTextParser sharedParser, CultureInfo currentCulture)
        {
            if (useFastCoordinatePath)
            {
                int fontSize = hint.FontSize;
                float lineHeight = hint.LineHeight;
                float xCoord = hint.XCoordinate;
                float yCoord = hint.YCoordinate;
                HintAlignment alignment = hint.Alignment;
                HintVerticalAlign yAlign = hint.YCoordinateAlign;

                CachedHintFragment? cached = hint.GetCachedFragment();
                if (cached is not null && cached.Matches(rawText, fontSize, lineHeight, xCoord, yCoord, alignment, yAlign, currentCulture))
                {
                    return cached.Area;
                }

                LineMetric[] metrics = sharedParser.ParseMetricsReadOnly(rawText, fontSize);
                CoordinateTools.ComputeDimensions(metrics, lineHeight, out float width, out float height);

                float yBottom = CoordinateTools.ComputeYCoordinate(yCoord, height, yAlign, HintVerticalAlign.Bottom);
                float xCoordinate = CoordinateTools.ComputeXCoordinateWithAlignment(xCoord, width, alignment);
                return new TextArea
                {
                    Top = yBottom - height,
                    Bottom = yBottom,
                    Left = xCoordinate - (width * 0.5f),
                    Right = xCoordinate + (width * 0.5f),
                };
            }
            else
            {
                float xCoordinate = coordinateTool.GetXCoordinateWithAlignment(hint);
                float yCoordinate = coordinateTool.GetYCoordinate(hint, HintVerticalAlign.Bottom);

                float width = coordinateTool.GetTextWidth(hint);
                float height = coordinateTool.GetTextHeight(hint);

                return new TextArea
                {
                    Top = yCoordinate - height,
                    Bottom = yCoordinate,
                    Left = xCoordinate - (width * 0.5f),
                    Right = xCoordinate + (width * 0.5f),
                };
            }
        }

        private Hint? ParseToHint(
            DynamicHint dynamicHint,
            string rawText,
            List<TextArea> colliders,
            RichTextParser sharedParser,
            ParserScratch scratch,
            out float dhWidth,
            out float dhHeight,
            out LineMetric[]? rawMetrics)
        {
            if (useFastCoordinatePath)
            {
                rawMetrics = sharedParser.ParseMetricsReadOnly(rawText, dynamicHint.FontSize);
                CoordinateTools.ComputeDimensions(rawMetrics, dynamicHint.LineHeight, out dhWidth, out dhHeight);
            }
            else
            {
                rawMetrics = null;
                dhWidth = coordinateTool.GetTextWidth(dynamicHint);
                dhHeight = coordinateTool.GetTextHeight(dynamicHint);
            }

            // Hoist all DynamicHint properties to stack locals (zero repeated reads in BFS)
            float targetX = dynamicHint.TargetX;
            float targetY = dynamicHint.TargetY;
            float leftOffset = (dhWidth * 0.5f) + dynamicHint.LeftMargin;
            float rightOffset = (dhWidth * 0.5f) + dynamicHint.RightMargin;
            float topOffset = dhHeight + dynamicHint.TopMargin;
            float bottomMargin = dynamicHint.BottomMargin;
            float bottomBoundary = dynamicHint.BottomBoundary;
            float topBoundary = dynamicHint.TopBoundary;
            float rightBoundary = dynamicHint.RightBoundary;
            float leftBoundary = dynamicHint.LeftBoundary;
            Guid guid = dynamicHint.Guid;

            int lastHit = 0;

            // Check target position before checking the cache
            if (!HasAnyCollision(colliders, targetX - leftOffset, targetX + rightOffset, targetY - topOffset, targetY + bottomMargin, ref lastHit))
            {
                dynamicHintPositionCache?.TryRemove(guid, out _);
                return RentConfiguredHint(dynamicHint, targetX, targetY, scratch);
            }

            ICache<Guid, ValueTuple<float, float>> positionCache = GetOrCreatePositionCache();
            if (positionCache.TryGet(guid, out ValueTuple<float, float> cachedPosition))
            {
                float cx = cachedPosition.Item1;
                float cy = cachedPosition.Item2;
                if (!HasAnyCollision(colliders, cx - leftOffset, cx + rightOffset, cy - topOffset, cy + bottomMargin, ref lastHit))
                {
                    return RentConfiguredHint(dynamicHint, cx, cy, scratch);
                }
            }

            // Determine if we can use O(1) flat bitset for BFS visited tracking
            // Steps are dx * 50 and dy * 10
            int minDx = targetX > leftBoundary ? -((int)Math.Ceiling((targetX - leftBoundary) / 50.0)) : 0;
            int maxDx = targetX < rightBoundary ? (int)Math.Ceiling((rightBoundary - targetX) / 50.0) : 0;
            int minDy = targetY > topBoundary ? -((int)Math.Ceiling((targetY - topBoundary) / 10.0)) : 0;
            int maxDy = targetY < bottomBoundary ? (int)Math.Ceiling((bottomBoundary - targetY) / 10.0) : 0;

            long colsLong = (long)maxDx - minDx + 1;
            long rowsLong = (long)maxDy - minDy + 1;
            bool useBitset = colsLong > 0 && rowsLong > 0 && (colsLong * rowsLong) <= MaxBitsetGridCells;

            Queue<long> bfsQueue = scratch.BfsQueue;
            bfsQueue.Clear();

            if (useBitset)
            {
                int cols = (int)colsLong;
                int totalCells = cols * (int)rowsLong;
                uint[] bits = scratch.GetClearedBitset(totalCells);

                int originIdx = ((0 - minDy) * cols) + (0 - minDx);
                bits[originIdx >> 5] |= 1u << (originIdx & 31);
                bfsQueue.Enqueue(PackOffset(0, 0));

                while (bfsQueue.Count > 0)
                {
                    long packed = bfsQueue.Dequeue();
                    int dx = (int)(packed >> 32);
                    int dy = (int)packed;

                    float x = targetX + (dx * 50f);
                    float y = targetY + (dy * 10f);

                    if (!HasAnyCollision(colliders, x - leftOffset, x + rightOffset, y - topOffset, y + bottomMargin, ref lastHit))
                    {
                        positionCache.Add(guid, ValueTuple.Create(x, y));
                        return RentConfiguredHint(dynamicHint, x, y, scratch);
                    }

                    if (y < bottomBoundary)
                    {
                        int ndy = dy + 1;
                        if (ndy <= maxDy)
                        {
                            int bitIdx = ((ndy - minDy) * cols) + (dx - minDx);
                            uint mask = 1u << (bitIdx & 31);
                            if ((bits[bitIdx >> 5] & mask) == 0)
                            {
                                bits[bitIdx >> 5] |= mask;
                                bfsQueue.Enqueue(PackOffset(dx, ndy));
                            }
                        }
                    }

                    if (y > topBoundary)
                    {
                        int ndy = dy - 1;
                        if (ndy >= minDy)
                        {
                            int bitIdx = ((ndy - minDy) * cols) + (dx - minDx);
                            uint mask = 1u << (bitIdx & 31);
                            if ((bits[bitIdx >> 5] & mask) == 0)
                            {
                                bits[bitIdx >> 5] |= mask;
                                bfsQueue.Enqueue(PackOffset(dx, ndy));
                            }
                        }
                    }

                    if (x < rightBoundary)
                    {
                        int ndx = dx + 1;
                        if (ndx <= maxDx)
                        {
                            int bitIdx = ((dy - minDy) * cols) + (ndx - minDx);
                            uint mask = 1u << (bitIdx & 31);
                            if ((bits[bitIdx >> 5] & mask) == 0)
                            {
                                bits[bitIdx >> 5] |= mask;
                                bfsQueue.Enqueue(PackOffset(ndx, dy));
                            }
                        }
                    }

                    if (x > leftBoundary)
                    {
                        int ndx = dx - 1;
                        if (ndx >= minDx)
                        {
                            int bitIdx = ((dy - minDy) * cols) + (ndx - minDx);
                            uint mask = 1u << (bitIdx & 31);
                            if ((bits[bitIdx >> 5] & mask) == 0)
                            {
                                bits[bitIdx >> 5] |= mask;
                                bfsQueue.Enqueue(PackOffset(ndx, dy));
                            }
                        }
                    }
                }
            }
            else
            {
                HashSet<long> visited = scratch.BfsVisited;
                visited.Clear();

                long origin = PackOffset(0, 0);
                visited.Add(origin);
                bfsQueue.Enqueue(origin);

                while (bfsQueue.Count > 0)
                {
                    long packed = bfsQueue.Dequeue();
                    int dx = (int)(packed >> 32);
                    int dy = (int)packed;

                    float x = targetX + (dx * 50f);
                    float y = targetY + (dy * 10f);

                    if (!HasAnyCollision(colliders, x - leftOffset, x + rightOffset, y - topOffset, y + bottomMargin, ref lastHit))
                    {
                        positionCache.Add(guid, ValueTuple.Create(x, y));
                        return RentConfiguredHint(dynamicHint, x, y, scratch);
                    }

                    if (y < bottomBoundary)
                    {
                        long next = PackOffset(dx, dy + 1);
                        if (visited.Add(next))
                            bfsQueue.Enqueue(next);
                    }

                    if (y > topBoundary)
                    {
                        long next = PackOffset(dx, dy - 1);
                        if (visited.Add(next))
                            bfsQueue.Enqueue(next);
                    }

                    if (x < rightBoundary)
                    {
                        long next = PackOffset(dx + 1, dy);
                        if (visited.Add(next))
                            bfsQueue.Enqueue(next);
                    }

                    if (x > leftBoundary)
                    {
                        long next = PackOffset(dx - 1, dy);
                        if (visited.Add(next))
                            bfsQueue.Enqueue(next);
                    }
                }
            }

            // Failed to find a position, return according to DynamicHintStrategy
            if (dynamicHint.Strategy == DynamicHintStrategy.StayInPosition)
            {
                return RentConfiguredHint(dynamicHint, targetX, targetY, scratch);
            }

            // DynamicHintStrategy.Hide
            return null;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private Hint RentConfiguredHint(DynamicHint dynamicHint, float x, float y, ParserScratch scratch)
        {
            Hint hint = useThreadLocalPools ? scratch.RentLocalHint() : hintPool.Rent();
            scratch.RentedHints.Add(hint);
            hint.Set(dynamicHint, x, y);
            return hint;
        }

        private bool MatchesCachedHintsLocked(IReadOnlyList<IReadOnlyList<AbstractHint>> allGroups)
        {
            HintStateRecord[]? records = cachedRecords;
            int recordCount = cachedRecordCount;
            if (recordCount == 0)
            {
                for (int i = 0; i < allGroups.Count; i++)
                {
                    IReadOnlyList<AbstractHint> group = allGroups[i];
                    for (int j = 0; j < group.Count; j++)
                    {
                        if (group[j] is not null)
                            return false;
                    }
                }

                return true;
            }

            if (records is null)
                return false;

            int k = 0;
            int groupCount = allGroups.Count;
            for (int i = 0; i < groupCount; i++)
            {
                IReadOnlyList<AbstractHint> group = allGroups[i];
                int count = group.Count;
                for (int j = 0; j < count; j++)
                {
                    AbstractHint? h = group[j];
                    if (h is null)
                        continue;

                    if (k >= recordCount)
                        return false;

                    HintStateRecord rec = records[k++];
                    long packed = PackVersionAndHide(h.StateVersion, h.Hide);
                    if (packed != rec.PackedVersionAndHide || !ReferenceEquals(h.Content.GetText(), rec.RawText))
                        return false;
                }
            }

            return k == recordCount;
        }

        private void UpdateWholeMessageCacheLocked(
            HintCollection collection,
            long colVersion,
            IReadOnlyList<IReadOnlyList<AbstractHint>> allGroups,
            CultureInfo culture,
            List<HintStateRecord> snapshotRecords,
            string finalMessage)
        {
            int count = snapshotRecords.Count;
            if (count > 0)
            {
                if (cachedRecords is null || cachedRecords.Length < count)
                {
                    int newLen = Math.Max(16, count);
                    cachedRecords = new HintStateRecord[newLen];
                }

                for (int i = 0; i < count; i++)
                    cachedRecords[i] = snapshotRecords[i];

                if (cachedRecordCount > count)
                    Array.Clear(cachedRecords, count, cachedRecordCount - count);
            }
            else if (cachedRecords is not null && cachedRecordCount > 0)
            {
                Array.Clear(cachedRecords, 0, cachedRecordCount);
            }

            cachedRecordCount = count;
            cachedCollection = collection;
            cachedCollectionVersion = colVersion;
            cachedGroupsSnapshot = allGroups;
            cachedCulture = culture;
            cachedMessage = finalMessage;
        }

        private void ParseToRichText(in HintRenderEntry entry, StringBuilder messageBuilder, RichTextParser sharedParser)
        {
            Hint hint = entry.Hint;
            string rawText = entry.RawText;

            // Remove illegal tags (lock-free cache lookup on hits)
            string cleanText = RemoveIllegalTags(rawText);

            // Reuse already-parsed line metrics when no illegal tags were removed
            LineMetric[] lineList = ReferenceEquals(cleanText, rawText) && entry.RawMetrics is not null
                ? entry.RawMetrics
                : sharedParser.ParseMetricsReadOnly(cleanText, hint.FontSize);

            AppendFormattedLines(
                messageBuilder,
                lineList,
                hint.FontSize,
                hint.LineHeight,
                hint.XCoordinate,
                entry.YTop,
                hint.Alignment);
        }

        private string RemoveIllegalTags(string raw)
        {
            if (string.IsNullOrEmpty(raw))
                return string.Empty;

            int length = raw.Length;
            int firstIllegal = -1;

            for (int i = 0; i < length; i++)
            {
                char c = raw[i];
                if (c == '{' || c == '}')
                {
                    firstIllegal = i;
                    break;
                }

                if (c == '<' &&
                    (StartsWithIgnoreCaseLowerLiteral(raw, i, "<line-height=") ||
                     StartsWithIgnoreCaseLowerLiteral(raw, i, "<voffset=") ||
                     StartsWithIgnoreCaseLowerLiteral(raw, i, "<pos=") ||
                     StartsWithIgnoreCaseLowerLiteral(raw, i, "</voffset>")))
                {
                    firstIllegal = i;
                    break;
                }
            }

            if (firstIllegal == -1)
                return raw;

            if (IllegalTagCache.TryGet(raw, out string cachedClean))
                return cachedClean;

            StringBuilder sb = stringBuilderPool.Rent();
            try
            {
                if (firstIllegal > 0)
                    sb.Append(raw, 0, firstIllegal);

                int idx = firstIllegal;
                while (idx < length)
                {
                    char c = raw[idx];

                    // Remove all { and } since {} are somehow not displayable
                    if (c == '{' || c == '}')
                    {
                        idx++;
                        continue;
                    }

                    // Remove all illegal tags
                    if (c == '<')
                    {
                        if (StartsWithIgnoreCaseLowerLiteral(raw, idx, "<line-height=") ||
                            StartsWithIgnoreCaseLowerLiteral(raw, idx, "<voffset=") ||
                            StartsWithIgnoreCaseLowerLiteral(raw, idx, "<pos="))
                        {
                            int closeIndex = raw.IndexOf('>', idx);
                            if (closeIndex != -1)
                            {
                                idx = closeIndex + 1; // Skip the whole tag
                                continue;
                            }
                        }
                        else if (StartsWithIgnoreCaseLowerLiteral(raw, idx, "</voffset>"))
                        {
                            idx += 10; // Skip "</voffset>"
                            continue;
                        }
                    }

                    sb.Append(c);
                    idx++;
                }

                string cleaned = sb.ToString();
                IllegalTagCache.Add(raw, cleaned);
                return cleaned;
            }
            finally
            {
                stringBuilderPool.Return(sb);
            }
        }

        private readonly struct HintStateRecord
        {
            public HintStateRecord(long packedVersionAndHide, string? rawText)
            {
                PackedVersionAndHide = packedVersionAndHide;
                RawText = rawText;
            }

            public long PackedVersionAndHide { get; }

            public string? RawText { get; }
        }

        private readonly struct HintRenderEntry : IComparable<HintRenderEntry>
        {
            public HintRenderEntry(Hint hint, string rawText, float yBottom, float yTop, LineMetric[]? rawMetrics, CachedHintFragment? cachedFragment)
            {
                Hint = hint;
                RawText = rawText;
                YBottom = yBottom;
                YTop = yTop;
                RawMetrics = rawMetrics;
                CachedFragment = cachedFragment;
            }

            public Hint Hint { get; }

            public string RawText { get; }

            public float YBottom { get; }

            public float YTop { get; }

            public LineMetric[]? RawMetrics { get; }

            public CachedHintFragment? CachedFragment { get; }

            public int CompareTo(HintRenderEntry other) => YBottom.CompareTo(other.YBottom);
        }

        private static class DefaultCoordinateTools
        {
            public static readonly CoordinateTools Instance = new();
        }

        private sealed class DynamicHintPriorityComparer : IComparer<DynamicHint>
        {
            public int Compare(DynamicHint x, DynamicHint y) => y.Priority - x.Priority;
        }

        private sealed class ParserScratch
        {
            private const int MaxLocalHints = 32;

            private readonly List<Hint> localHintPool = new(16);
            private uint[] bitset = new uint[256];
            private StringBuilder localMessageBuilder = new(2000);

            public RichTextParser LocalRichTextParser { get; } = new();

            public StringBuilder LocalMessageBuilder => localMessageBuilder;

            public List<HintStateRecord> SnapshotRecords { get; } = new(64);

            public List<Hint> RentedHints { get; } = new(64);

            public List<TextArea> DynamicHintColliders { get; } = new(64);

            public List<HintRenderEntry> OrderedHintGroups { get; } = new(64);

            public List<HintRenderEntry> SortBuffer { get; } = new(64);

            public List<DynamicHint> DynamicHints { get; } = new(32);

            public Queue<long> BfsQueue { get; } = new(256);

            public HashSet<long> BfsVisited { get; } = [];

            public StringBuilder FragmentBuilder { get; } = new(256);

            public void ResetLocalMessageBuilder()
            {
                localMessageBuilder = new StringBuilder(2000);
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public Hint RentLocalHint()
            {
                int last = localHintPool.Count - 1;
                if (last >= 0)
                {
                    Hint h = localHintPool[last];
                    localHintPool.RemoveAt(last);
                    return h;
                }

                return new Hint();
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void ReturnLocalHint(Hint h)
            {
                h.ResetFields();
                if (localHintPool.Count < MaxLocalHints)
                    localHintPool.Add(h);
            }

            public uint[] GetClearedBitset(int bitCount)
            {
                int words = (bitCount + 31) >> 5;
                if (bitset.Length < words)
                {
                    int newLen = bitset.Length;
                    while (newLen < words)
                        newLen <<= 1;
                    bitset = new uint[newLen];
                }
                else
                {
                    Array.Clear(bitset, 0, words);
                }

                return bitset;
            }
        }
    }
}
