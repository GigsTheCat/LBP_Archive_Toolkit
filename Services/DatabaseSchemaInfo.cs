using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;

namespace LbpArchiveToolkit.Services
{
    internal sealed class DatabaseSchemaInfo
    {
        public bool HasFtsTable { get; private set; }
        public bool HasTagsFtsTable { get; private set; }
        public bool HasContribsTable { get; private set; }
        public bool HasContribFtsTable { get; private set; }
        public bool HasObjectContribsTable { get; private set; }
        public bool HasObjectContribFtsTable { get; private set; }
        public bool HasObjectOriginsTable { get; private set; }
        public bool HasHashIndex { get; set; }
        public bool HasIncompleteEarthPatch { get; private set; }

        public string ColGame { get; private set; } = "NULL";
        public string ColDate { get; private set; } = "NULL";
        public string ColDesc { get; private set; } = "NULL";
        public string ColPlay { get; private set; } = "NULL";
        public string ColCompletion { get; private set; } = "NULL";
        public string ColHeart { get; private set; } = "NULL";
        public string ColYays { get; private set; } = "NULL";
        public string ColGenre { get; private set; } = "NULL";
        public string ColHash { get; private set; } = "NULL";
        public string ColIcon { get; private set; } = "NULL";
        public string ColLabels { get; private set; } = "NULL";
        public string ColCommunityLabels { get; private set; } = "NULL";
        public string ColTags { get; private set; } = "NULL";
        public string ColMmPick { get; private set; } = "NULL";
        public string ColInitiallyLocked { get; private set; } = "NULL";
        public string ColIsSubLevel { get; private set; } = "NULL";
        public string ColShareable { get; private set; } = "NULL";
        public string ColMinPlayers { get; private set; } = "NULL";
        public string ColMaxPlayers { get; private set; } = "NULL";
        public string ColLevelType { get; private set; } = "NULL";
        public string ColBackground { get; private set; } = "NULL";
        public string ColIsAdventurePlanet { get; private set; } = "NULL";
        public string ColLocationX { get; private set; } = "NULL";
        public string ColLocationY { get; private set; } = "NULL";

        public bool HasUserTable { get; private set; }
        public bool HasSlotTable { get; private set; }
        public string UserColIcon { get; private set; } = "NULL";
        public string UserColHeartCount { get; private set; } = "NULL";
        public string UserColLbp1UsedSlots { get; private set; } = "NULL";
        public string UserColLbp2UsedSlots { get; private set; } = "NULL";
        public string UserColLbp3UsedSlots { get; private set; } = "NULL";
        public string UserColLocationX { get; private set; } = "NULL";
        public string UserColLocationY { get; private set; } = "NULL";
        public string UserColPlanets { get; private set; } = "NULL";
        public string UserColCommentsEnabled { get; private set; } = "NULL";

        public void Resolve(SqliteConnection conn)
        {
            var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var cmdInfo = new SqliteCommand("PRAGMA table_info(slot)", conn))
            using (var readerInfo = cmdInfo.ExecuteReader())
            {
                while (readerInfo.Read()) columns.Add(readerInfo.GetString(1));
            }
            HasSlotTable = columns.Count > 0;

            using (var cmdTables = new SqliteCommand(
                "SELECT name FROM sqlite_master WHERE type='table' AND name IN ('slot_fts', 'slot_tags_fts', 'level_contributors', 'level_contributors_fts', 'object_contributors', 'object_contributors_fts', 'object_origins', '_earth_patch_state')",
                conn))
            using (var reader = cmdTables.ExecuteReader())
            {
                var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                while (reader.Read()) tables.Add(reader.GetString(0));

                HasFtsTable = tables.Contains("slot_fts");
                HasTagsFtsTable = tables.Contains("slot_tags_fts");
                HasContribsTable = tables.Contains("level_contributors");
                HasContribFtsTable = tables.Contains("level_contributors_fts");
                HasObjectContribsTable = tables.Contains("object_contributors");
                HasObjectContribFtsTable = tables.Contains("object_contributors_fts");
                HasObjectOriginsTable = tables.Contains("object_origins");
                HasIncompleteEarthPatch = tables.Contains("_earth_patch_state");
            }

            ColGame = GetDbColumn(columns, "gameVersion", "game");
            ColDate = GetDbColumn(columns, "timestamp", "publishDate", "firstPublished", "timeCreated");
            ColDesc = GetDbColumn(columns, "description", "desc");
            ColPlay = GetDbColumn(columns, "playCount", "plays", "play_count");
            ColCompletion = GetDbColumn(columns, "completionCount", "completions");
            ColHeart = GetDbColumn(columns, "heartCount", "hearts", "heart_count");
            ColYays = GetDbColumn(columns, "yayCount", "yays", "thumbsUp", "thumbs_up", "upvotes");
            ColGenre = GetDbColumn(columns, "genre", "levelGenre", "level_genre");
            ColHash = GetDbColumn(columns, "rootLevel", "root_level", "rootLevelHash", "hash");
            ColIcon = GetDbColumn(columns, "icon", "iconHash");
            ColLabels = GetDbColumn(columns, "authorLabels");
            ColCommunityLabels = GetDbColumn(columns, "labels", "communityLabels");
            ColTags = GetDbColumn(columns, "tags");
            ColMmPick = GetDbColumn(columns, "mmpick", "mmPick", "mm_pick", "teamPick", "teampick", "isMmPick");
            ColInitiallyLocked = GetDbColumn(columns, "initiallyLocked", "locked");
            ColIsSubLevel = GetDbColumn(columns, "isSubLevel", "subLevel");
            ColShareable = GetDbColumn(columns, "shareable");
            ColMinPlayers = GetDbColumn(columns, "minPlayers", "min_players", "playerMin");
            ColMaxPlayers = GetDbColumn(columns, "maxPlayers", "max_players", "playerMax");
            ColLevelType = GetDbColumn(columns, "levelType", "level_type");
            ColBackground = GetDbColumn(columns, "background", "backgroundGuid", "background_guid");
            ColIsAdventurePlanet = GetDbColumn(columns, "isAdventurePlanet", "adventurePlanet", "is_adventure_planet");
            ColLocationX = GetDbColumn(columns, "locationX", "location_x");
            ColLocationY = GetDbColumn(columns, "locationY", "location_y");

            var userColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var cmdUserInfo = new SqliteCommand("PRAGMA table_info(user)", conn))
            using (var readerUser = cmdUserInfo.ExecuteReader())
            {
                while (readerUser.Read()) userColumns.Add(readerUser.GetString(1));
            }

            HasUserTable = userColumns.Count > 0;
            UserColIcon = GetDbColumn(userColumns, "icon", "iconHash");
            UserColHeartCount = GetDbColumn(userColumns, "heartCount", "hearts", "heart_count");
            UserColLbp1UsedSlots = GetDbColumn(userColumns, "lbp1UsedSlots");
            UserColLbp2UsedSlots = GetDbColumn(userColumns, "lbp2UsedSlots");
            UserColLbp3UsedSlots = GetDbColumn(userColumns, "lbp3UsedSlots");
            UserColLocationX = GetDbColumn(userColumns, "locationX", "location_x");
            UserColLocationY = GetDbColumn(userColumns, "locationY", "location_y");
            UserColPlanets = GetDbColumn(userColumns, "planets");
            UserColCommentsEnabled = GetDbColumn(userColumns, "commentsEnabled", "comments_enabled");

            using var cmdIndex = new SqliteCommand("SELECT count(*) FROM sqlite_master WHERE type='index' AND name='idx_slot_hash'", conn);
            HasHashIndex = Convert.ToInt32(cmdIndex.ExecuteScalar()) > 0;
        }

        private static string GetDbColumn(HashSet<string> columns, params ReadOnlySpan<string> candidates)
        {
            foreach (var c in candidates)
            {
                if (columns.Contains(c)) return c;
            }
            return "NULL";
        }
    }
}
