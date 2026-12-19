using System;
using System.Collections.Generic;
using System.Numerics;
using ExileCore2;
using ExileCore2.Shared.Enums;

namespace CombatAgent.Features.Targeting.EntityInformation
{
    // Supply chests of the Conquerors stay shut until their guards are dead. The guards are ordinary monsters
    // of the map without any mark, so everything close to a shut chest counts as one of them.
    public class SupplyChests
    {
        public const float GuardRadius = 45f;    // grid units around the chest
        private const string ChestPath = "Metadata/Chests/Conquerors/Supplies";

        // Shut chests of this map. Remembered, because the game drops objects from its list for moments.
        private readonly Dictionary<uint, Vector2> _shut = new();
        private uint _area;

        public static bool IsSupplyChest(string path) =>
            path != null && path.StartsWith(ChestPath, StringComparison.Ordinal);

        public void Update(GameController gc)
        {
            try
            {
                EnterArea(gc.IngameState.Data.CurrentAreaHash);
                foreach (var chest in gc.EntityListWrapper.ValidEntitiesByType[EntityType.Chest])
                    if (IsSupplyChest(chest.Path)) See(chest.Id, chest.GridPos, chest.IsOpened);
            }
            catch { }    // the game list can change while it is read; the next tick tries again
        }

        public void EnterArea(uint area)
        {
            if (area == _area) return;
            _area = area;
            _shut.Clear();
        }

        public void See(uint id, Vector2 position, bool opened)
        {
            if (opened) _shut.Remove(id);
            else _shut[id] = position;
        }

        public bool IsGuarding(Vector2 monster)
        {
            foreach (var chest in _shut.Values)
                if (Vector2.DistanceSquared(chest, monster) <= GuardRadius * GuardRadius) return true;
            return false;
        }
    }
}
