using System;
using System.Diagnostics;
using System.Threading;

namespace RenderPipeline.Timing
{
    /// <summary>
    /// High-precision frame timing and logic-tick boundary tracker.
    /// Separates display pacing from Terraria's fixed 60 Hz simulation accumulator.
    /// </summary>
    public sealed class FrameClock
    {
        private readonly Stopwatch _limiterWatch = Stopwatch.StartNew();
        private readonly Stopwatch _frameWatch = Stopwatch.StartNew();
        private long _lastDrawTimestamp;

        public double TargetLogicFrameTime { get; private set; } = 1.0 / 60.0;
        public bool UnlockedTimingActive { get; private set; }
        public bool WasLogicTick { get; private set; }
        public bool IsPartialFrame => UnlockedTimingActive && !WasLogicTick;
        public float Alpha { get; private set; }
        public double LastFrameDurationMs { get; private set; }
        public float DrawElapsedTicks { get; private set; } = 1f;
        public long DisplayFrameCount { get; private set; }
        public long LogicTickCount { get; private set; }

        public void SetTargetLogicFrameTime(double seconds)
        {
            if (seconds > 0.0)
                TargetLogicFrameTime = seconds;
        }

        public void Reset()
        {
            UnlockedTimingActive = false;
            WasLogicTick = false;
            Alpha = 0f;
            LastFrameDurationMs = 0.0;
            DrawElapsedTicks = 1f;
            DisplayFrameCount = 0;
            LogicTickCount = 0;
            _lastDrawTimestamp = 0;
            _limiterWatch.Restart();
            _frameWatch.Restart();
        }

        /// <summary>
        /// Sleep + spin-wait software frame limiter for Capped mode.
        /// XNA's IsFixedTimeStep relies on coarse OS timers that overshoot by several FPS.
        /// </summary>
        public void PaceFrame(int maxFps)
        {
            double targetMs = 1000.0 / Math.Max(1, maxFps);
            double elapsed = _limiterWatch.Elapsed.TotalMilliseconds;
            if (elapsed < targetMs)
            {
                double remaining = targetMs - elapsed;
                if (remaining > 2.0)
                    Thread.Sleep((int)(remaining - 1.5));
                while (_limiterWatch.Elapsed.TotalMilliseconds < targetMs)
                    Thread.SpinWait(100);
            }
            _limiterWatch.Restart();
        }

        public void RecordUpdateComplete(bool timingActive, bool didLogicTick, double updateTimeAccumulator)
        {
            UnlockedTimingActive = timingActive;
            if (!timingActive)
            {
                WasLogicTick = true;
                Alpha = 1f;
                return;
            }

            DisplayFrameCount++;
            WasLogicTick = didLogicTick;
            if (didLogicTick)
                LogicTickCount++;

            double rawAlpha = TargetLogicFrameTime > 0.0 ? updateTimeAccumulator / TargetLogicFrameTime : 0.0;
            if (rawAlpha < 0.0) rawAlpha = 0.0;
            else if (rawAlpha > 1.0) rawAlpha = 1.0;
            Alpha = (float)rawAlpha;
        }

        public void BeginDrawFrame()
        {
            long now = Stopwatch.GetTimestamp();
            if (_lastDrawTimestamp == 0)
            {
                LastFrameDurationMs = 1000.0 / 60.0;
                DrawElapsedTicks = 1f;
            }
            else
            {
                double seconds = (now - _lastDrawTimestamp) / (double)Stopwatch.Frequency;
                if (seconds < 0.0) seconds = 0.0;
                LastFrameDurationMs = seconds * 1000.0;
                DrawElapsedTicks = (float)Math.Min(3.0, seconds * 60.0);
            }
            _lastDrawTimestamp = now;
        }
    }
}
