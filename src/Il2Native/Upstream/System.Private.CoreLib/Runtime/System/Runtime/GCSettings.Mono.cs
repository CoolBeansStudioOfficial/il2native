// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace System.Runtime
{
    public partial class GCSettings
    {
        public static bool IsServerGC => false;

        // il2native: the modes as .NET's workstation collector keeps them (Interactive at first; NoGCRegion while one is
        // in progress, when no other may be set); no collector runs, so a mode changes nothing else a program sees
        private static GCLatencyMode GetGCLatencyMode() => GC.InNoGCRegion ? GCLatencyMode.NoGCRegion : (GCLatencyMode)GC.LatencyMode;

        private static SetLatencyModeStatus SetGCLatencyMode(GCLatencyMode newLatencyMode)
        {
            if (GC.InNoGCRegion) return SetLatencyModeStatus.NoGCInProgress;
            GC.LatencyMode = (int)newLatencyMode;
            return SetLatencyModeStatus.Succeeded;
        }

        // il2native: CompactOnce lasts until the next full blocking collection, as on .NET
        private static GCLargeObjectHeapCompactionMode GetLOHCompactionMode() => GC.CompactLohOnce ? GCLargeObjectHeapCompactionMode.CompactOnce : GCLargeObjectHeapCompactionMode.Default;

        private static void SetLOHCompactionMode(GCLargeObjectHeapCompactionMode newLOHCompactionMode) => GC.CompactLohOnce = newLOHCompactionMode == GCLargeObjectHeapCompactionMode.CompactOnce;
    }
}
