namespace NOVR.VrUi;

// Ranks map icons near the VR cursor the way a desktop click behaves. Selected units are
// skipped, so repeated clicks work through a group. Pure logic, no Unity objects.
internal static class MapIconPicking
{
    internal const int NotPickable = int.MaxValue;

    // Lower is better. Icons with the same rank compete on distance to the cursor.
    //   isAirbase:       airbase icon, otherwise a unit
    //   isSelected:      a unit that is already targeted
    //   underCursor:     the cursor is on the icon itself, not just close to it
    //   choosingAirbase: no live aircraft, so the map is used to pick a spawn airbase
    //   allowSelected:   Shift is held, which clicks selected units to deselect them
    internal static int Rank(bool isAirbase, bool isSelected, bool underCursor, bool choosingAirbase, bool allowSelected)
    {
        // Airbases come first while choosing where to spawn, and last while flying.
        if (isAirbase)
            return !choosingAirbase ? 4 : underCursor ? 0 : 2;

        if (isSelected && !allowSelected) return NotPickable;
        return underCursor ? 1 : 3;
    }

    internal static bool IsBetter(int rank, float sqrDistance, int bestRank, float bestSqrDistance) =>
        rank != NotPickable && (rank < bestRank || (rank == bestRank && sqrDistance < bestSqrDistance));
}
