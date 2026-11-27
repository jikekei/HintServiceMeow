namespace HintServiceMeow.Core.Models.Parser
{
    using System.Runtime.CompilerServices;

    internal struct TextArea
    {
        public float Top { get; set; }

        public float Bottom { get; set; }

        public float Left { get; set; }

        public float Right { get; set; }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly bool HasIntersection(in TextArea area)
        {
            return !(Left >= area.Right || area.Left >= Right || Top >= area.Bottom || area.Top >= Bottom);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly bool HasIntersection(TextArea area)
        {
            return !(Left >= area.Right || area.Left >= Right || Top >= area.Bottom || area.Top >= Bottom);
        }
    }
}
