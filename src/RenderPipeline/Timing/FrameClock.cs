using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace RenderPipeline.Timing
{
    /// <summary>
    /// High-precision frame timing and logic-tick boundary tracker.
    ///
    /// Uses an absolute phase target timestamp rather than Stopwatch.Restart() so tiny
    /// per-frame overruns do not accumulate into steady FPS drift (e.g. 230 instead of 240).
    /// Acquires a 1 ms OS timer period while unlocked timing is active and avoids Thread.Sleep
    /// during the final 3.5 ms window to prevent Windows scheduler oversleep spikes.
    /// </summary>
    public sealed class FrameClock : IDisposable
    {
        private const double SleepGuardMs = 3.5;
        private const double SleepMarginMs = 2.5;

        [DllImport("winmm.dll")]
        private static extern uint timeBeginPeriod(uint uPeriod);

        [DllImport("winmm.dll")]
        private static extern uint timeEndPeriod(uint uPeriod);

        private long _nextTargetTimestamp;
        private long _lastDrawTimestamp;
        private bool _highResTimerActive;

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

        public void SetHighResolutionTimer(bool enabled)
        {
            if (enabled == _highResTimerActive)
                return;

            try
            {
                if (enabled)
                {
                    if (timeBeginPeriod(1) == 0)
                        _highResTimerActive = true;
                }
                else
                {
                    timeEndPeriod(1);
                    _highResTimerActive = false;
                }
            }
            catch
            {
                _highResTimerActive = false;
            }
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
            _nextTargetTimestamp = 0;
            _lastDrawTimestamp = 0;
        }

        /// <summary>
        /// Phase-locked hybrid sleep + spin frame limiter for Capped mode.
        /// At 240 FPS (4.167 ms frame budget), remaining wait is below SleepGuardMs so
        /// the limiter uses pure SpinWait with zero OS timer oversleep jitter.
        /// </summary>
        public void PaceFrame(int maxFps)
        {
            long freq = Stopwatch.Frequency;
            long frameTicks = Math.Max(1L, (long)Math.Round(freq / (double)Math.Max(1, maxFps)));
            long now = Stopwatch.GetTimestamp();

            if (_nextTargetTimestamp == 0 || now > _nextTargetTimestamp + frameTicks * 2)
            {
                _nextTargetTimestamp = now + frameTicks;
                return;
            }

            long remainingTicks = _nextTargetTimestamp - now;
            if (remainingTicks > 0)
            {
                double remainingMs = remainingTicks * 1000.0 / freq;
                if (remainingMs > SleepGuardMs)
                {
                    int sleepMs = (int)(remainingMs - SleepMarginMs);
                    if (sleepMs > 0)
                        Thread.Sleep(sleepMs);
                }

                while (Stopwatch.GetTimestamp() < _nextTargetTimestamp)
                    Thread.SpinWait(64);
            }

            // Advance by exact period to preserve long-term FPS accuracy without drift.
            _nextTargetTimestamp += frameTicks;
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

        public void Dispose()
        {
            SetHighResolutionTimer(false);
        }
    }
}
