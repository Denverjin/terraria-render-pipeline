namespace RenderPipeline.Timing
{
    /// <summary>
    /// Fixed-rate credit scheduler for Terraria's four-stage Color lighting pipeline
    /// (MinimapUpdate -> ExportMetrics -> Scan -> Blur).
    ///
    /// Staggering rule: on logic-tick frames, a single due stage (credit in [1, 2)) is
    /// deferred to the following partial frame so the logic tick, lighting stage, and
    /// RenderToTargets layer redraw land on three distinct frames above 60 FPS.
    /// </summary>
    public sealed class LightingCadence
    {
        public const int DefaultFullRelightsPerSecond = 15;
        private const double StagesPerFullRelight = 4.0;
        private const double MaxCredit = StagesPerFullRelight;

        private double _stagesPerSecond;
        private double _credit = MaxCredit;
        private long _lastStamp;
        private bool _started;

        public int FullRelightsPerSecond { get; private set; }
        public bool IsEnabled => FullRelightsPerSecond > 0;
        public long ExecutedStages { get; private set; }
        public long SkippedStages { get; private set; }

        public LightingCadence(int fullRelightsPerSecond = DefaultFullRelightsPerSecond)
        {
            Configure(fullRelightsPerSecond);
        }

        public static int ParseOption(string option)
        {
            if (string.IsNullOrEmpty(option))
                return DefaultFullRelightsPerSecond;

            switch (option.Trim())
            {
                case "15 Hz (Vanilla)":
                case "15":
                    return 15;
                case "30 Hz":
                case "30":
                    return 30;
                case "60 Hz":
                case "60":
                    return 60;
                case "Every Frame":
                case "0":
                    return 0;
                default:
                    return DefaultFullRelightsPerSecond;
            }
        }

        public void Configure(int fullRelightsPerSecond)
        {
            int clamped = fullRelightsPerSecond < 0 ? 0 : fullRelightsPerSecond;
            FullRelightsPerSecond = clamped;
            _stagesPerSecond = clamped * StagesPerFullRelight;
            Reset();
        }

        public void Reset()
        {
            _credit = MaxCredit;
            _lastStamp = 0;
            _started = false;
            ExecutedStages = 0;
            SkippedStages = 0;
        }

        public bool Step(long nowTimestamp, long frequency, bool isLogicTickFrame)
        {
            if (!IsEnabled)
            {
                ExecutedStages++;
                return true;
            }

            if (_started && frequency > 0)
            {
                long delta = nowTimestamp - _lastStamp;
                if (delta > 0)
                    _credit += delta * _stagesPerSecond / frequency;
            }

            _started = true;
            _lastStamp = nowTimestamp;

            if (_credit > MaxCredit)
                _credit = MaxCredit;

            if (_credit < 1.0 || (isLogicTickFrame && _credit < 2.0))
            {
                SkippedStages++;
                return false;
            }

            _credit -= 1.0;
            ExecutedStages++;
            return true;
        }
    }
}
