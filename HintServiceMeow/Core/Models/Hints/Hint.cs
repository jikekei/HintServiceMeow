namespace HintServiceMeow.Core.Models.Hints
{
    using System.Runtime.CompilerServices;
    using System.Threading;
    using HintServiceMeow.Core.Enum;
    using HintServiceMeow.Core.Models.Parser;

    /// <summary>
    /// Represents a hint displayed at a fixed position on the player's screen.
    /// </summary>
    public class Hint : AbstractHint
    {
        private int alignment = (int)HintAlignment.Center;
        private int yCoordinateAlign = (int)HintVerticalAlign.Middle;

        private float xCoordinate = 0f;
        private float yCoordinate = 700f;

        private CachedHintFragment? cachedFragment;
        private string? lastObservedRawText;

        #region Constructors

        /// <summary>
        /// Initializes a new instance of the <see cref="Hint"/> class with default values.
        /// </summary>
        public Hint()
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="Hint"/> class by copying properties from an existing hint.
        /// </summary>
        /// <param name="hint">The hint whose properties are copied into this instance.</param>
        public Hint(Hint hint)
            : base(hint)
        {
            yCoordinate = Volatile.Read(ref hint.yCoordinate);
            xCoordinate = Volatile.Read(ref hint.xCoordinate);
            alignment = Volatile.Read(ref hint.alignment);
            yCoordinateAlign = Volatile.Read(ref hint.yCoordinateAlign);
        }

        internal Hint(DynamicHint hint, float x, float y)
            : base(hint)
        {
            yCoordinate = y;
            xCoordinate = x;
            alignment = (int)HintAlignment.Center;
            yCoordinateAlign = (int)HintVerticalAlign.Bottom;
        }
        #endregion

        /// <summary>
        /// Gets or sets the Y coordinate of the hint. Higher Y coordinate means lower position
        /// Select from 0 to 1080 on any screen.
        /// </summary>
        public float YCoordinate
        {
            get => Volatile.Read(ref yCoordinate);

            set
            {
                float prev = Interlocked.Exchange(ref yCoordinate, value);
                if (prev.Equals(value))
                    return;

                OnHintUpdated(nameof(YCoordinate));
            }
        }

        /// <summary>
        /// Gets or sets the horizontal offset of the hint. Higher X coordinate means more to the right
        /// This value should be between -1200 to 1200 including text length.
        /// </summary>
        public float XCoordinate
        {
            get => Volatile.Read(ref xCoordinate);

            set
            {
                float prev = Interlocked.Exchange(ref xCoordinate, value);
                if (prev.Equals(value))
                    return;

                OnHintUpdated(nameof(XCoordinate));
            }
        }

        /// <summary>
        /// Gets or sets alignment of the hint.
        /// </summary>
        public HintAlignment Alignment
        {
            get => (HintAlignment)Volatile.Read(ref alignment);

            set
            {
                int newVal = (int)value;
                if (Interlocked.Exchange(ref alignment, newVal) == newVal)
                    return;

                OnHintUpdated(nameof(Alignment));
            }
        }

        /// <summary>
        /// Gets or sets the vertical alignment reference point used when interpreting <see cref="YCoordinate"/>.
        /// </summary>
        public HintVerticalAlign YCoordinateAlign
        {
            get => (HintVerticalAlign)Volatile.Read(ref yCoordinateAlign);

            set
            {
                int newVal = (int)value;
                if (Interlocked.Exchange(ref yCoordinateAlign, newVal) == newVal)
                    return;

                OnHintUpdated(nameof(YCoordinateAlign));
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal CachedHintFragment? GetCachedFragment() => Volatile.Read(ref cachedFragment);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void SetCachedFragment(CachedHintFragment? fragment) => Volatile.Write(ref cachedFragment, fragment);

        /// <summary>
        /// Two-hit admission check: returns true if this hint's raw text reference was already observed
        /// unchanged on a previous render, indicating a stable hint worth caching its rendered fragment.
        /// </summary>
        /// <param name="rawText">Current raw text reference.</param>
        /// <returns>True when the hint is stable across renders.</returns>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool ShouldPromoteRenderCache(string rawText)
        {
            string? previous = Interlocked.Exchange(ref lastObservedRawText, rawText);
            return ReferenceEquals(previous, rawText);
        }

        /// <summary>
        /// Not thread safe. Should only be used in pool.
        /// </summary>
        /// <param name="dynamicHint">The dynamic hint to be transform.</param>
        /// <param name="x">The X Coordinate.</param>
        /// <param name="y">The Y Coordinate.</param>
        internal void Set(DynamicHint dynamicHint, float x, float y)
        {
            this.CopyFieldsFrom(dynamicHint);

            this.xCoordinate = x;
            this.yCoordinate = y;
            this.alignment = (int)HintAlignment.Center;
            this.yCoordinateAlign = (int)HintVerticalAlign.Bottom;
            this.cachedFragment = null;
            this.lastObservedRawText = null;
        }

        internal override void ResetFields()
        {
            base.ResetFields();
            this.cachedFragment = null;
            this.lastObservedRawText = null;
        }
    }
}
