namespace HintServiceMeow.Core.Utilities.Tools
{
    using System;
    using System.Collections.Generic;
    using System.Runtime.CompilerServices;
    using HintServiceMeow.Core.Enum;
    using HintServiceMeow.Core.Interface;
    using HintServiceMeow.Core.Models.Hints;
    using HintServiceMeow.Core.Models.Parser;
    using HintServiceMeow.Core.Utilities.Parser;

    /// <summary>
    /// Used to help calculate coordinate for hints.
    /// </summary>
    internal class CoordinateTools : ICoordinateTools
    {
        private const float CanvasHalfWidth = 1200f;

        private readonly IPool<RichTextParser> richTextParserPool;

        public CoordinateTools(IPool<RichTextParser>? richTextParserPool = null)
        {
            this.richTextParserPool = richTextParserPool ?? Pools.RichTextParserPool.Instance;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float ComputeYCoordinate(float rawYCoordinate, float textHeight, HintVerticalAlign from, HintVerticalAlign to)
        {
            if (from == to)
                return rawYCoordinate;

            float offset = from switch
            {
                HintVerticalAlign.Top => textHeight,
                HintVerticalAlign.Middle => textHeight * 0.5f,
                HintVerticalAlign.Bottom => 0f,
                _ => throw new ArgumentOutOfRangeException(nameof(from), from, null),
            };

            offset -= to switch
            {
                HintVerticalAlign.Top => textHeight,
                HintVerticalAlign.Middle => textHeight * 0.5f,
                HintVerticalAlign.Bottom => 0f,
                _ => throw new ArgumentOutOfRangeException(nameof(to), to, null),
            };

            return rawYCoordinate + offset;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float ComputeXCoordinateWithAlignment(float xCoordinate, float textWidth, HintAlignment alignment)
        {
            return alignment switch
            {
                HintAlignment.Left => xCoordinate - CanvasHalfWidth + (textWidth * 0.5f),
                HintAlignment.Right => xCoordinate + CanvasHalfWidth - (textWidth * 0.5f),
                _ => xCoordinate,
            };
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ComputeDimensions(IReadOnlyList<LineInfo> lineInfos, float lineHeight, out float maxWidth, out float totalHeight)
        {
            int count = lineInfos.Count;
            if (count == 0)
            {
                maxWidth = 0f;
                totalHeight = 0f;
                return;
            }

            float w = 0f;
            float h = 0f;
            for (int i = 0; i < count; i++)
            {
                LineInfo line = lineInfos[i];
                if (line.Width > w)
                    w = line.Width;
                h += line.Height + lineHeight;
            }

            maxWidth = w;
            totalHeight = h > 0f ? h - lineHeight : 0f;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ComputeDimensions(LineMetric[] lineMetrics, float lineHeight, out float maxWidth, out float totalHeight)
        {
            int count = lineMetrics.Length;
            if (count == 0)
            {
                maxWidth = 0f;
                totalHeight = 0f;
                return;
            }

            float w = 0f;
            float h = 0f;
            for (int i = 0; i < count; i++)
            {
                LineMetric line = lineMetrics[i];
                if (line.Width > w)
                    w = line.Width;
                h += line.Height + lineHeight;
            }

            maxWidth = w;
            totalHeight = h > 0f ? h - lineHeight : 0f;
        }

        public float GetYCoordinate(Hint hint, HintVerticalAlign to)
        {
            if (hint == null)
                throw new ArgumentNullException(nameof(hint), "Hint cannot be null.");

            return GetYCoordinate(hint, hint.YCoordinateAlign, to);
        }

        public float GetYCoordinate(Hint hint, HintVerticalAlign from, HintVerticalAlign to)
        {
            if (hint == null)
                throw new ArgumentNullException(nameof(hint), "Hint cannot be null.");

            return ComputeYCoordinate(hint.YCoordinate, GetTextHeight(hint), from, to);
        }

        public float GetYCoordinate(float rawYCoordinate, float textHeight, HintVerticalAlign from, HintVerticalAlign to)
        {
            return ComputeYCoordinate(rawYCoordinate, textHeight, from, to);
        }

        public float GetXCoordinateWithAlignment(Hint hint)
        {
            if (hint == null)
                throw new ArgumentNullException(nameof(hint), "Hint cannot be null.");

            return GetXCoordinateWithAlignment(hint, hint.Alignment);
        }

        public float GetXCoordinateWithAlignment(Hint hint, HintAlignment alignment)
        {
            float width = GetTextWidth(hint);
            return ComputeXCoordinateWithAlignment(hint.XCoordinate, width, alignment);
        }

        public float GetTextWidth(AbstractHint hint)
        {
            if (hint == null)
                throw new ArgumentNullException(nameof(hint), "Hint cannot be null.");

            return GetTextWidth(hint.Content.GetText(), hint.FontSize);
        }

        public float GetTextWidth(string? text, int fontSize, HintAlignment align = HintAlignment.Center)
        {
            LineMetric[] metrics = GetLineMetrics(text, fontSize);

            float max = 0f;
            for (int i = 0; i < metrics.Length; i++)
            {
                float w = metrics[i].Width;
                if (w > max)
                    max = w;
            }

            return max;
        }

        public float GetTextHeight(AbstractHint hint)
        {
            if (hint == null)
                throw new ArgumentNullException(nameof(hint), "Hint cannot be null.");

            return GetTextHeight(hint.Content.GetText(), hint.FontSize, hint.LineHeight);
        }

        public float GetTextHeight(string? text, int fontSize, float lineHeight)
        {
            if (fontSize < 0)
                throw new ArgumentOutOfRangeException(nameof(fontSize), "Font size must be greater than zero.");

            if (lineHeight < 0)
                throw new ArgumentOutOfRangeException(nameof(lineHeight), "Line height cannot be negative.");

            LineMetric[] metrics = GetLineMetrics(text, fontSize);

            float height = 0f;
            for (int i = 0; i < metrics.Length; i++)
            {
                height += metrics[i].Height + lineHeight;
            }

            return height > 0f ? height - lineHeight : 0f; // Remove the line height of the last line
        }

        public IReadOnlyList<LineInfo> GetLineInfos(string? text, int fontSize, HintAlignment align = HintAlignment.Center)
        {
            RichTextParser parser = richTextParserPool.Rent();
            try
            {
                return parser.ParseTextReadOnly(text, fontSize, align);
            }
            finally
            {
                richTextParserPool.Return(parser);
            }
        }

        private LineMetric[] GetLineMetrics(string? text, int fontSize)
        {
            RichTextParser parser = richTextParserPool.Rent();
            try
            {
                return parser.ParseMetricsReadOnly(text, fontSize);
            }
            finally
            {
                richTextParserPool.Return(parser);
            }
        }
    }
}
