using System;
using System.Collections.Generic;

namespace LightGreen.Core
{
    /// <summary>
    /// Hysteresis, cooldown, and overflow policies for bounded live effect queues (<c>Footprints</c>,
    /// <c>ScorchMarks</c>, <c>EffectLights</c>).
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

        /// <summary>
        /// Removes overflow items past <paramref name="room"/> from the tail of <paramref name="incoming"/> BEFORE
        /// invoking <paramref name="onDropped"/>, so membership checks against <paramref name="incoming"/> never see
        /// the dropped element itself.
        /// </summary>
        internal static void DropIncomingOverflow<T>(List<T> incoming, int room, Action<T> onDropped)
        {
            int keep = Math.Max(0, room);
            for (int i = incoming.Count - 1; i >= keep; i--)
            {
                T dropped = incoming[i];
                incoming.RemoveAt(i);
                onDropped?.Invoke(dropped);
            }
        }
    }
}
