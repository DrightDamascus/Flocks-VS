using System;
using Vintagestory.API.Common;
using Vintagestory.API.Server;

namespace Flocks
{
    public static class Players
    {
        /// <summary>
        /// The player's entity, or null. AllOnlinePlayers can briefly hold a player who is joining or leaving, and on the
        /// server ServerPlayer.Entity reads worlddata.EntityPlayer, which throws while that player has no world data.
        /// Such a player is skipped rather than failing the whole tick (a server log full of errors from Migration, 0.22.1).
        /// </summary>
        public static EntityPlayer EntityOf(IPlayer p)
        {
            try { return p?.Entity; }
            catch (NullReferenceException) { return null; }
        }

        /// <summary>A player who is in the world and playing (see EntityOf).</summary>
        public static bool Playing(IPlayer p)
        {
            if (EntityOf(p) == null) return false;
            if (p is not IServerPlayer sp) return true;
            try { return sp.ConnectionState == EnumClientState.Playing; }
            catch (NullReferenceException) { return false; }
        }
    }
}
