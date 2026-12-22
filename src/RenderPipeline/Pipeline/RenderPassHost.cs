using System;
using System.Collections.Generic;
using System.Diagnostics;
using Microsoft.Xna.Framework.Graphics;
using TerrariaModder.Core.Logging;

namespace RenderPipeline.Pipeline
{
    /// <summary>
    /// Ordered registry and execution host for IRenderPass instances.
    /// Supports stage-level hot replacement (e.g. swapping LegacyBridgePass -> GpuLightingPass)
    /// and tracks per-pass execution time in microseconds.
    /// </summary>
    public sealed class RenderPassHost
    {
        public sealed class PassEntry
        {
            public IRenderPass Pass;
            public double LastUs;
            public double EmaUs;
        }

        private readonly List<PassEntry> _entries = new List<PassEntry>();
        private readonly ILogger _log;
        private GraphicsDevice _attachedDevice;

        public IReadOnlyList<PassEntry> Entries => _entries;

        public RenderPassHost(ILogger log = null)
        {
            _log = log;
        }

        public void RegisterOrReplace(IRenderPass pass)
        {
            if (pass == null) throw new ArgumentNullException(nameof(pass));

            for (int i = 0; i < _entries.Count; i++)
            {
                if (_entries[i].Pass.Stage == pass.Stage)
                {
                    var oldPass = _entries[i].Pass;
                    SafeDetach(oldPass);
                    _entries[i].Pass = pass;
                    _entries[i].LastUs = 0.0;
                    _entries[i].EmaUs = 0.0;
                    if (_attachedDevice != null)
                        SafeAttach(pass, _attachedDevice);
                    _log?.Info($"[RenderPassHost] Replaced stage {pass.Stage}: {oldPass.DisplayName} -> {pass.DisplayName} ({pass.BackendKind})");
                    return;
                }
            }

            _entries.Add(new PassEntry { Pass = pass });
            _entries.Sort((a, b) => a.Pass.Stage.CompareTo(b.Pass.Stage));
            if (_attachedDevice != null)
                SafeAttach(pass, _attachedDevice);
            _log?.Info($"[RenderPassHost] Registered stage {pass.Stage}: {pass.DisplayName} ({pass.BackendKind})");
        }

        public IRenderPass GetPass(RenderStage stage)
        {
            for (int i = 0; i < _entries.Count; i++)
            {
                if (_entries[i].Pass.Stage == stage)
                    return _entries[i].Pass;
            }
            return null;
        }

        public bool IsStageOverridden(RenderStage stage)
        {
            var pass = GetPass(stage);
            return pass != null && pass.IsEnabled && pass.OverridesVanilla;
        }

        public void AttachAll(GraphicsDevice device)
        {
            if (device == null || ReferenceEquals(_attachedDevice, device))
                return;

            _attachedDevice = device;
            for (int i = 0; i < _entries.Count; i++)
                SafeAttach(_entries[i].Pass, device);
        }

        public void DetachAll()
        {
            for (int i = 0; i < _entries.Count; i++)
                SafeDetach(_entries[i].Pass);
            _attachedDevice = null;
        }

        public void ExecuteStageRange(RenderStage minStage, RenderStage maxStage, ref RenderFrameContext context)
        {
            for (int i = 0; i < _entries.Count; i++)
            {
                var entry = _entries[i];
                var pass = entry.Pass;
                if (pass.Stage < minStage || pass.Stage > maxStage || !pass.IsEnabled)
                    continue;

                long start = Stopwatch.GetTimestamp();
                try
                {
                    pass.Execute(ref context);
                }
                catch (Exception ex)
                {
                    _log?.Error($"[RenderPassHost] Pass '{pass.Id}' threw: {ex.Message}");
                }
                double us = (Stopwatch.GetTimestamp() - start) * 1_000_000.0 / Stopwatch.Frequency;
                entry.LastUs = us;
                entry.EmaUs = entry.EmaUs <= 0.0 ? us : (entry.EmaUs * 0.90 + us * 0.10);
            }
        }

        private void SafeAttach(IRenderPass pass, GraphicsDevice device)
        {
            try { pass.OnAttach(device); }
            catch (Exception ex) { _log?.Error($"[RenderPassHost] OnAttach failed for '{pass.Id}': {ex.Message}"); }
        }

        private void SafeDetach(IRenderPass pass)
        {
            try { pass.OnDetach(); }
            catch (Exception ex) { _log?.Error($"[RenderPassHost] OnDetach failed for '{pass.Id}': {ex.Message}"); }
        }
    }
}
