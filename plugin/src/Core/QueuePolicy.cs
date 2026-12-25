using System;

namespace LightGreen.Core
{
    /// <summary>
    /// Hysteresis and cooldown policy for compacting and trimming bounded live effect queues
    /// (<c>Footprints</c>, <c>ScorchMarks</c>): caps O(cap) scans at a bounded cadence under high-activity bursts
    /// while converging back to <c>&lt;= cap</c> once the cooldown elapses.
    /// </summary>
    internal static class QueuePolicy
    {
        internal static bool ShouldCompactAndTrim(
            int liveCount, int cap, float now, float lastCompactTime, int minSlack, float cooldownSeconds)
        {
            if (liveCount <= cap) return false;
            int slackCap = cap + Math.Max(minSlack, cap / 8);
            return liveCount >= slackCap || now - lastCompactTime >= cooldownSeconds;
        }
    }
}
