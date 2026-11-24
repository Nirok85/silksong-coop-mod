using System;

namespace SilksongCoop.Mod.State
{
    internal static class WorldObjectMatch
    {
        internal static bool IsAtPropPosition(float x, float y, float packetX, float packetY)
        {
            const float tolerance = 0.25f;
            float dx = x - packetX;
            float dy = y - packetY;
            return dx * dx + dy * dy <= tolerance * tolerance;
        }

        internal static T? FindUnique<T>(T[] candidates, Predicate<T> matches) where T : class
        {
            T? match = null;
            foreach (var candidate in candidates)
            {
                if (!matches(candidate)) continue;
                if (match != null) return null;
                match = candidate;
            }
            return match;
        }
    }
}
