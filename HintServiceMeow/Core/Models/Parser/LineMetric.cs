namespace HintServiceMeow.Core.Models.Parser
{
    /// <summary>
    /// Lightweight per-line layout metric without per-character array allocations.
    /// Used by HintParser and CoordinateTools where only raw text, width, and height are required.
    /// </summary>
    internal readonly struct LineMetric
    {
        public LineMetric(string rawText, float width, float height)
        {
            RawText = rawText;
            Width = width;
            Height = height;
        }

        public string RawText { get; }

        public float Width { get; }

        public float Height { get; }
    }
}
