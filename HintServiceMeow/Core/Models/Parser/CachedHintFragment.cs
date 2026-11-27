namespace HintServiceMeow.Core.Models.Parser
{
    using System.Globalization;
    using System.Runtime.CompilerServices;
    using HintServiceMeow.Core.Enum;

    /// <summary>
    /// Immutable cached layout and pre-formatted rich text fragment for a static <see cref="Hints.Hint"/>.
    /// Safely shared across worker threads via volatile reference reads/writes without locking.
    /// </summary>
    internal sealed class CachedHintFragment
    {
        public CachedHintFragment(
            string rawText,
            int fontSize,
            float lineHeight,
            float xCoordinate,
            float yCoordinate,
            HintAlignment alignment,
            HintVerticalAlign yCoordinateAlign,
            CultureInfo culture,
            float yBottom,
            float yTop,
            TextArea area,
            string formattedRichText)
        {
            RawText = rawText;
            FontSize = fontSize;
            LineHeight = lineHeight;
            XCoordinate = xCoordinate;
            YCoordinate = yCoordinate;
            Alignment = alignment;
            YCoordinateAlign = yCoordinateAlign;
            Culture = culture;
            YBottom = yBottom;
            YTop = yTop;
            Area = area;
            FormattedRichText = formattedRichText;
        }

        public string RawText { get; }

        public int FontSize { get; }

        public float LineHeight { get; }

        public float XCoordinate { get; }

        public float YCoordinate { get; }

        public HintAlignment Alignment { get; }

        public HintVerticalAlign YCoordinateAlign { get; }

        public CultureInfo Culture { get; }

        public float YBottom { get; }

        public float YTop { get; }

        public TextArea Area { get; }

        public string FormattedRichText { get; }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Matches(
            string rawText,
            int fontSize,
            float lineHeight,
            float xCoordinate,
            float yCoordinate,
            HintAlignment alignment,
            HintVerticalAlign yAlign,
            CultureInfo culture)
        {
            return ReferenceEquals(RawText, rawText)
                && FontSize == fontSize
                && LineHeight.Equals(lineHeight)
                && XCoordinate.Equals(xCoordinate)
                && YCoordinate.Equals(yCoordinate)
                && Alignment == alignment
                && YCoordinateAlign == yAlign
                && ReferenceEquals(Culture, culture);
        }
    }
}
