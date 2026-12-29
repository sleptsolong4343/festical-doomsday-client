namespace FesticalDoomsday.Client.Backend;

/// <summary>
/// Finds a free tile for placing a new city building: every known building
/// occupies the square of its footprint Size starting at its server-reported
/// Position, and the search walks outward ring by ring from the castle (or
/// the first positioned building). Coordinates the server already refused for
/// this building type are skipped, so a rejected placement advances to the
/// next candidate instead of retrying the same tile. When an open-tile test is
/// given, the whole footprint must pass it.
/// </summary>
public static class CityPlacement
{
    private const int MaxRadius = 80;

    public static (int X, int Y)? FindFreeCoord(
        IReadOnlyList<CityBuildingInfo> buildings,
        uint buildingType,
        uint newSize,
        Func<uint, uint> sizeOf,
        IReadOnlySet<(uint BuildingType, int X, int Y)> rejected,
        Func<int, int, bool>? isOpen = null)
    {
        var occupied = new List<(int X, int Y, int Side)>();
        CityBuildingInfo? anchorBuilding = null;
        foreach (var building in buildings)
        {
            if (!building.HasPosition)
                continue;
            occupied.Add((building.PositionX, building.PositionY, Side(sizeOf(building.Type))));
            if (anchorBuilding is null ||
                (building.Type == CityGrowthPlanner.CastleBuildingType &&
                 anchorBuilding.Type != CityGrowthPlanner.CastleBuildingType))
            {
                anchorBuilding = building;
            }
        }

        var (anchorX, anchorY) = anchorBuilding is { } anchor
            ? (anchor.PositionX, anchor.PositionY)
            : (0, 0);
        var newSide = Side(newSize);
        for (var radius = 0; radius <= MaxRadius; radius++)
        {
            for (var dx = -radius; dx <= radius; dx++)
            {
                for (var dy = -radius; dy <= radius; dy++)
                {
                    if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != radius)
                        continue;
                    var x = anchorX + dx;
                    var y = anchorY + dy;
                    if (rejected.Contains((buildingType, x, y)))
                        continue;
                    if (occupied.Any(rect => Overlaps(x, y, newSide, rect.X, rect.Y, rect.Side)))
                        continue;
                    if (isOpen is not null && !FootprintOpen(x, y, newSide, isOpen))
                        continue;
                    return (x, y);
                }
            }
        }

        return null;
    }

    private static int Side(uint size) => size == 0 ? 1 : (int)size;

    private static bool FootprintOpen(int x, int y, int side, Func<int, int, bool> isOpen)
    {
        for (var dx = 0; dx < side; dx++)
        {
            for (var dy = 0; dy < side; dy++)
            {
                if (!isOpen(x + dx, y + dy))
                    return false;
            }
        }

        return true;
    }

    private static bool Overlaps(int ax, int ay, int aSide, int bx, int by, int bSide) =>
        ax < bx + bSide && bx < ax + aSide && ay < by + bSide && by < ay + aSide;
}
