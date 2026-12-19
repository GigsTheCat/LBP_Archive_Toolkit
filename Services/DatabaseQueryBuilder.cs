using LbpArchiveToolkit.Models;
using LbpArchiveToolkit.Utils;
using Microsoft.Data.Sqlite;
using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace LbpArchiveToolkit.Services
{
    internal readonly record struct LevelSearchQueryPlan(
        string Sql,
        List<SqliteParameter> Parameters,
        bool NeedsCSharpFiltering,
        long ReqL0,
        long ReqL1,
        long ReqT0,
        long ReqT1,
        long ExL0,
        long ExL1,
        long ExT0,
        long ExT1,
        int ParsedLimit,
        long? PublishedAfterUnix,
        long? PublishedBeforeUnix);

    internal static class DatabaseQueryBuilder
    {
        private static readonly long MinUnixSeconds = DateTimeOffset.MinValue.ToUnixTimeSeconds();
        private static readonly long MaxUnixSeconds = DateTimeOffset.MaxValue.ToUnixTimeSeconds();

        internal sealed class DateCache
        {
            private readonly Dictionary<long, string> _dayCache = new();
            private readonly Dictionary<string, string> _stringCache = new();

            public string Resolve(SqliteDataReader reader, int colIndex)
            {
                if (reader.GetFieldType(colIndex) == typeof(string))
                {
                    string strVal = reader.GetString(colIndex);
                    string truncated = strVal.Length <= 10 ? strVal : strVal.Substring(0, 10);
                    if (_stringCache.TryGetValue(truncated, out string? cached) && cached != null)
                        return cached;
                    _stringCache[truncated] = truncated;
                    return truncated;
                }

                if (!TryReadUnixSeconds(reader, colIndex, out long unixSeconds))
                    return "Unknown";

                long dayBucket = Math.DivRem(unixSeconds, 86400L, out long rem);
                if (rem < 0) dayBucket--;
                if (_dayCache.TryGetValue(dayBucket, out string? cachedDate) && cachedDate != null)
                    return cachedDate;

                string date = DateTimeOffset.FromUnixTimeSeconds(dayBucket * 86400L).ToString("yyyy-MM-dd");
                _dayCache[dayBucket] = date;
                return date;
            }
        }

        private static readonly FrozenDictionary<string, int> _genreToIntMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            {"Platformer", 1}, {"Versus", 2}, {"Arcade", 3}, {"Cinematic", 4}, {"Fighter", 5},
            {"RPG", 6}, {"Shooter", 7}, {"Survival", 8}, {"Tutorial", 9}, {"Music", 10},
            {"Vehicle", 11}, {"Social", 12}, {"Sports", 13}, {"Puzzle", 14}
        }.ToFrozenDictionary();

        private static readonly FrozenDictionary<int, string> _intToGenreMap = new Dictionary<int, string>
        {
            {1, "Platformer"}, {2, "Versus"}, {3, "Arcade"}, {4, "Cinematic"}, {5, "Fighter"},
            {6, "RPG"}, {7, "Shooter"}, {8, "Survival"}, {9, "Tutorial"}, {10, "Music"},
            {11, "Vehicle"}, {12, "Social"}, {13, "Sports"}, {14, "Puzzle"}
        }.ToFrozenDictionary();

        public static readonly FrozenSet<string> ActualGenres = [
            with(StringComparer.OrdinalIgnoreCase),
            "Arcade", "Cinematic", "Driving", "Fighter", "FirstOrThirdPerson",
            "Gallery", "MiniGames", "Multiplayer", "Platform", "PlatformerRaces",
            "PlatformShooter", "Puzzle", "RPG", "Shooter", "Social", "Sports",
            "Story", "Strategy", "SurvivalChallenge", "TOP_DOWN", "Tutorial",
            "UniquePlatformer", "VehicleShooter"
        ];

        private static readonly FrozenDictionary<string, int> _tagToIndexMap = TagParser.GetNames()
            .Select((name, index) => new { name, index })
            .ToFrozenDictionary(x => x.name, x => x.index, StringComparer.OrdinalIgnoreCase);

        private static readonly System.Buffers.SearchValues<char> _ftsBadChars = System.Buffers.SearchValues.Create("^*()[]{}:;+\"");

        public static string SanitizeFts(string input)
        {
            if (input.AsSpan().IndexOfAny(_ftsBadChars) == -1)
                return input;

            int badCount = 0;
            foreach (char c in input)
                if (_ftsBadChars.Contains(c)) badCount++;

            return string.Create(input.Length - badCount, input, (span, state) =>
            {
                int i = 0;
                foreach (char c in state)
                    if (!_ftsBadChars.Contains(c)) span[i++] = c;
            });
        }

        // Escapes LIKE wildcards (\, %, _) so user input matches literally.
        // Note: ESCAPE '\' applies per LIKE expression, so every LIKE clause needs its own ESCAPE '\\'.
        internal static string EscapeLike(string value) =>
            value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

        private static string BuildCreatorFtsPhrase(string handle)
        {
            // Replace FTS syntax characters with spaces rather than deleting them so
            // FTS5 token boundaries (e.g. a"b -> "a b") still match the tokenized index.
            string phrase = handle;
            if (phrase.AsSpan().IndexOfAny(_ftsBadChars) != -1)
            {
                phrase = string.Create(phrase.Length, phrase, (span, state) =>
                {
                    for (int i = 0; i < state.Length; i++)
                        span[i] = _ftsBadChars.Contains(state[i]) ? ' ' : state[i];
                });
            }

            phrase = phrase.Trim();
            foreach (char c in phrase)
            {
                if (char.IsLetterOrDigit(c)) return phrase;
            }

            // Pure punctuation (e.g. "---") produces zero FTS5 tokens and would always
            // return 0 rows in MATCH; signal the caller to fall back to non-FTS.
            return string.Empty;
        }

        public static LevelSearchQueryPlan BuildLevelSearchQuery(
            DatabaseSchemaInfo schema,
            string keyword,
            bool exact,
            bool searchDesc,
            int gameFilter,
            string? genreFilter,
            string? limitFilter,
            AdvancedSearchCriteria advanced,
            bool searchById,
            bool isHashSearch,
            bool searchContributions,
            bool searchObjects,
            bool randomSingle,
            bool searchByCreator = false)
        {
            bool hasKeyword = !string.IsNullOrWhiteSpace(keyword);

            // Resolve the Level ID once; an unparseable or blank value makes the whole search match nothing
            // instead of silently falling back to a normal text search.
            long searchIdVal = 0;
            bool isIdSearch = searchById;
            bool idSearchValid = searchById && hasKeyword && long.TryParse(keyword.Trim(), out searchIdVal);

            long? publishedAfterUnix = advanced.PublishedAfter.HasValue
                ? new DateTimeOffset(DateTime.SpecifyKind(advanced.PublishedAfter.Value, DateTimeKind.Utc)).ToUnixTimeSeconds()
                : null;
            long? publishedBeforeUnix = advanced.PublishedBefore.HasValue
                ? new DateTimeOffset(DateTime.SpecifyKind(advanced.PublishedBefore.Value, DateTimeKind.Utc)).ToUnixTimeSeconds()
                : null;

            (long reqL0, long reqL1) = BuildLabelBitmask(advanced.RequiredLabels);
            (long reqT0, long reqT1) = BuildTagBitmask(advanced.RequiredTags);
            (long exL0, long exL1) = BuildLabelBitmask(advanced.ExcludedLabels);
            (long exT0, long exT1) = BuildTagBitmask(advanced.ExcludedTags);

            var queryBuilder = new StringBuilder();
            var parameters = new List<SqliteParameter>();

            bool hasTagsFilter = advanced.RequiredLabels.Count > 0 || advanced.RequiredTags.Count > 0 || advanced.IsTeamPick;
            bool useFtsForTags = hasTagsFilter && schema.HasTagsFtsTable && !hasKeyword && !isIdSearch && !isHashSearch;
            bool searchContribsActive = searchContributions && hasKeyword && !idSearchValid && !isHashSearch;
            bool searchObjectsActive = searchObjects && hasKeyword && !idSearchValid && !isHashSearch;
            bool searchByCreatorActive = searchByCreator && !isIdSearch && !isHashSearch;
            string creatorHandle = hasKeyword ? keyword.Trim() : "";
            string creatorFtsPhrase = searchByCreatorActive && hasKeyword ? BuildCreatorFtsPhrase(creatorHandle) : "";
            bool useFtsForCreator = searchByCreatorActive && schema.HasFtsTable && creatorFtsPhrase.Length > 0;
            bool isFtsContext = (schema.HasFtsTable && hasKeyword && !isIdSearch && !isHashSearch && (!searchByCreatorActive || useFtsForCreator))
                                || useFtsForTags || searchContribsActive || searchObjectsActive;
            string pfx = isFtsContext ? "s." : "";
            string SafeCol(string col) => col == "NULL" ? "NULL" : $"{pfx}{col}";

            AppendLevelSelectColumns(queryBuilder, schema, pfx);
            queryBuilder.Append(" FROM slot ");

            if (isFtsContext)
            {
                queryBuilder.Append("s ");

                if (hasKeyword && !isIdSearch && !isHashSearch && !searchContribsActive && !searchObjectsActive && (!searchByCreatorActive || useFtsForCreator))
                    queryBuilder.Append("INNER JOIN slot_fts f ON s.id = f.id ");

                if (useFtsForTags)
                    queryBuilder.Append("INNER JOIN slot_tags_fts tf ON s.id = tf.rowid ");

                queryBuilder.Append("WHERE 1=1 ");

                if (isIdSearch)
                {
                    if (idSearchValid)
                    {
                        queryBuilder.Append("AND s.id = @searchIdVal ");
                        parameters.Add(new SqliteParameter("@searchIdVal", searchIdVal));
                    }
                    else
                    {
                        queryBuilder.Append("AND 1=0 ");
                    }
                }
                else if (isHashSearch)
                {
                    if (schema.ColHash != "NULL" && hasKeyword)
                    {
                        queryBuilder.Append("AND ");
                        AppendHashCondition(queryBuilder, parameters, schema.ColHash, "s.", keyword);
                    }
                    else
                    {
                        queryBuilder.Append("AND 1=0 ");
                    }
                }
                else if (searchByCreator)
                {
                    if (hasKeyword)
                    {
                        if (useFtsForCreator)
                        {
                            queryBuilder.Append("AND slot_fts MATCH @matchCreator ");
                            parameters.Add(new SqliteParameter("@matchCreator", $"{{npHandle}} : (\"{creatorFtsPhrase}\")"));
                        }
                        queryBuilder.Append($"AND {pfx}npHandle = @creatorHandle COLLATE NOCASE ");
                        parameters.Add(new SqliteParameter("@creatorHandle", creatorHandle));
                    }
                    else
                    {
                        queryBuilder.Append("AND 1=0 ");
                    }
                }
                else if (hasKeyword)
                {
                    queryBuilder.Append("AND ");
                    if (searchContribsActive)
                    {
                        if (schema.HasContribFtsTable)
                            AppendFtsSubquery(queryBuilder, parameters, "level_contributors_fts", "@matchContrib", keyword, exact);
                        else if (schema.HasContribsTable)
                            AppendLikeSubquery(queryBuilder, parameters, "level_contributors", "Contrib", keyword, exact);
                        else
                            queryBuilder.Append("1=0 ");
                    }
                    else if (searchObjectsActive)
                    {
                        if (schema.HasObjectContribFtsTable)
                            AppendFtsSubquery(queryBuilder, parameters, "object_contributors_fts", "@matchObjContrib", keyword, exact);
                        else if (schema.HasObjectContribsTable)
                            AppendLikeSubquery(queryBuilder, parameters, "object_contributors", "ObjContrib", keyword, exact);
                        else
                            queryBuilder.Append("1=0 ");
                    }
                    else
                    {
                        BuildFtsSearchCondition(queryBuilder, parameters, keyword, exact, searchDesc);
                    }
                }

                if (useFtsForTags)
                {
                    List<string> tagTokens = [with(capacity: advanced.RequiredLabels.Count + advanced.RequiredTags.Count + 1)];
                    foreach (var l in advanced.RequiredLabels)
                    {
                        string ftsTag = l.Replace("LABEL_", "").Replace("_", "");
                        if (advanced.LabelMatchMode == 1)
                            tagTokens.Add($"\"LBL_{ftsTag}\"");
                        else if (advanced.LabelMatchMode == 2)
                            tagTokens.Add($"\"COMM_LBL_{ftsTag}\"");
                        else
                            tagTokens.Add($"(\"LBL_{ftsTag}\" OR \"COMM_LBL_{ftsTag}\")");
                    }
                    foreach (var t in advanced.RequiredTags) tagTokens.Add($"\"TAG_{t.Replace(" ", "")}\"");
                    if (advanced.IsTeamPick) tagTokens.Add("\"MM_PICK\"");

                    queryBuilder.Append(" AND slot_tags_fts MATCH @tagMatch");
                    parameters.Add(new SqliteParameter("@tagMatch", string.Join(" AND ", tagTokens)));
                }
            }
            else
            {
                queryBuilder.Append("WHERE 1=1 ");
                if (isIdSearch)
                {
                    if (idSearchValid)
                    {
                        queryBuilder.Append($"AND {pfx}id = @searchIdVal ");
                        parameters.Add(new SqliteParameter("@searchIdVal", searchIdVal));
                    }
                    else
                    {
                        queryBuilder.Append("AND 1=0 ");
                    }
                }
                else if (isHashSearch)
                {
                    if (schema.ColHash != "NULL" && hasKeyword)
                    {
                        queryBuilder.Append("AND ");
                        AppendHashCondition(queryBuilder, parameters, schema.ColHash, pfx, keyword);
                    }
                    else
                    {
                        queryBuilder.Append("AND 1=0 ");
                    }
                }
                else if (searchByCreator)
                {
                    if (hasKeyword)
                    {
                        queryBuilder.Append($"AND {pfx}npHandle = @creatorHandle COLLATE NOCASE ");
                        parameters.Add(new SqliteParameter("@creatorHandle", keyword.Trim()));
                    }
                    else
                    {
                        queryBuilder.Append("AND 1=0 ");
                    }
                }
                else if (hasKeyword)
                {
                    queryBuilder.Append("AND ");
                    BuildSearchCondition(queryBuilder, parameters, schema.ColDesc, keyword, exact, searchDesc);
                }
            }

            BuildFilters(queryBuilder, parameters, schema, gameFilter, genreFilter, pfx, advanced, useFtsForTags);

            AppendExcludedHandles(queryBuilder, parameters, schema, pfx, advanced);

            bool needsCSharpExclusionFiltering = exL0 != 0 || exL1 != 0 || exT0 != 0 || exT1 != 0 || advanced.PublishedAfter.HasValue || advanced.PublishedBefore.HasValue || advanced.ExcludeTeamPick;
            bool isAllLimit = limitFilter == "All" || string.IsNullOrEmpty(limitFilter);
            bool needsCSharpFiltering = (!useFtsForTags && (reqL0 != 0 || reqL1 != 0 || reqT0 != 0 || reqT1 != 0)) || needsCSharpExclusionFiltering;
            int parsedLimit = int.MaxValue;

            if (randomSingle)
            {
                if (!needsCSharpFiltering)
                {
                    string limitClause;
                    if (schema.HasFtsTable && hasKeyword && !searchContribsActive && !searchObjectsActive && !isIdSearch && !isHashSearch && !searchByCreatorActive)
                        limitClause = " ORDER BY f.rank LIMIT 20000";
                    else if (schema.ColHeart != "NULL")
                        limitClause = $" ORDER BY {SafeCol(schema.ColHeart)} DESC LIMIT 20000";
                    else
                        limitClause = " LIMIT 20000";

                    string baseQuery = queryBuilder.ToString();
                    queryBuilder.Clear();
                    queryBuilder.Append($"SELECT * FROM ({baseQuery}{limitClause}) ORDER BY RANDOM() LIMIT 1");
                }
                else
                {
                    // No SQL LIMIT: PassesCSharpFilters must see candidates past the top 20,000
                    // rows. The cap is enforced post-filter via ParsedLimit instead.
                    if (schema.HasFtsTable && hasKeyword && !searchContribsActive && !searchObjectsActive && !isIdSearch && !isHashSearch && !searchByCreatorActive)
                        queryBuilder.Append(" ORDER BY f.rank");
                    else if (schema.ColHeart != "NULL")
                        queryBuilder.Append($" ORDER BY {SafeCol(schema.ColHeart)} DESC");

                    parsedLimit = (isIdSearch || isHashSearch) ? 1 : 20000;
                }
            }
            else
            {
                if (schema.HasFtsTable && hasKeyword && !searchContribsActive && !searchObjectsActive && !isIdSearch && !isHashSearch && !searchByCreatorActive)
                {
                    if (isAllLimit || schema.ColHeart == "NULL")
                        queryBuilder.Append(" ORDER BY f.rank");
                    else
                        queryBuilder.Append($" ORDER BY {SafeCol(schema.ColHeart)} DESC");
                }
                else if (schema.ColHeart != "NULL")
                {
                    queryBuilder.Append($" ORDER BY {SafeCol(schema.ColHeart)} DESC");
                }

                if (isHashSearch || isIdSearch)
                {
                    parsedLimit = 1;
                    if (!needsCSharpFiltering) queryBuilder.Append(" LIMIT 1");
                }
                else if (!isAllLimit && int.TryParse(limitFilter, out parsedLimit))
                {
                    if (!needsCSharpFiltering) queryBuilder.Append($" LIMIT {parsedLimit}");
                }
            }

            return new LevelSearchQueryPlan(
                queryBuilder.ToString(),
                parameters,
                needsCSharpFiltering,
                reqL0, reqL1,
                reqT0, reqT1,
                exL0, exL1,
                exT0, exT1,
                parsedLimit,
                publishedAfterUnix,
                publishedBeforeUnix);
        }

        public static void AppendLevelSelectColumns(StringBuilder queryBuilder, DatabaseSchemaInfo schema, string pfx)
        {
            string SafeCol(string col) => col == "NULL" ? "NULL" : $"{pfx}{col}";

            queryBuilder.Append("SELECT ")
                        .Append(pfx).Append("id, ")
                        .Append(pfx).Append("npHandle, ")
                        .Append(pfx).Append("name, ")
                        .Append(SafeCol(schema.ColGame)).Append(", ")
                        .Append(SafeCol(schema.ColDate)).Append(", ")
                        .Append(SafeCol(schema.ColPlay)).Append(", ")
                        .Append(SafeCol(schema.ColCompletion)).Append(", ")
                        .Append(SafeCol(schema.ColHeart)).Append(", ")
                        .Append(SafeCol(schema.ColGenre)).Append(", ")
                        .Append(SafeCol(schema.ColHash)).Append(", ")
                        .Append(SafeCol(schema.ColIcon)).Append(", ")
                        .Append(SafeCol(schema.ColMmPick)).Append(", ")
                        .Append(SafeCol(schema.ColLabels)).Append(", ")
                        .Append(SafeCol(schema.ColTags)).Append(", ")
                        .Append(SafeCol(schema.ColCommunityLabels)).Append(", ")
                        .Append(SafeCol(schema.ColInitiallyLocked)).Append(", ")
                        .Append(SafeCol(schema.ColIsSubLevel)).Append(", ")
                        .Append(SafeCol(schema.ColShareable)).Append(", ")
                        .Append(SafeCol(schema.ColYays));
        }

        public static bool PassesCSharpFilters(
            SqliteDataReader reader,
            DatabaseSchemaInfo schema,
            AdvancedSearchCriteria advanced,
            in LevelSearchQueryPlan plan,
            byte[] sharedBlobBuffer)
        {
            if (plan.PublishedAfterUnix.HasValue || plan.PublishedBeforeUnix.HasValue)
            {
                if (reader.IsDBNull(4)) return false;

                if (reader.GetFieldType(4) == typeof(string))
                {
                    string rawStr = reader.GetString(4);
                    string trimmed = rawStr.Length <= 10 ? rawStr : rawStr.Substring(0, 10);
                    if (!DateTime.TryParse(trimmed, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out DateTime parsedDate))
                        return false;

                    if (advanced.PublishedAfter.HasValue && parsedDate < advanced.PublishedAfter.Value) return false;
                    if (advanced.PublishedBefore.HasValue && parsedDate > advanced.PublishedBefore.Value) return false;
                }
                else
                {
                    if (!TryReadUnixSeconds(reader, 4, out long unixSeconds)) return false;

                    if (plan.PublishedAfterUnix.HasValue && unixSeconds < plan.PublishedAfterUnix.Value) return false;
                    if (plan.PublishedBeforeUnix.HasValue && unixSeconds > plan.PublishedBeforeUnix.Value) return false;
                }
            }

            if (advanced.ExcludeTeamPick && !reader.IsDBNull(11) && reader.GetBoolean(11))
                return false;

            if (plan.ReqL0 != 0 || plan.ReqL1 != 0)
            {
                ReadBitmask(reader, 12, sharedBlobBuffer, out long l0, out long l1);
                long cL0 = 0, cL1 = 0;
                if (schema.ColCommunityLabels != "NULL")
                    ReadBitmask(reader, 14, sharedBlobBuffer, out cL0, out cL1);

                (long combinedL0, long combinedL1) = CombineLabelBitmasks(l0, l1, cL0, cL1, advanced.LabelMatchMode);
                if ((combinedL0 & plan.ReqL0) != plan.ReqL0 || (combinedL1 & plan.ReqL1) != plan.ReqL1)
                    return false;
            }

            if ((plan.ReqT0 != 0 || plan.ReqT1 != 0) && schema.ColTags != "NULL")
            {
                ReadBitmask(reader, 13, sharedBlobBuffer, out long t0, out long t1);
                if ((t0 & plan.ReqT0) != plan.ReqT0 || (t1 & plan.ReqT1) != plan.ReqT1)
                    return false;
            }

            if (plan.ExL0 != 0 || plan.ExL1 != 0)
            {
                ReadBitmask(reader, 12, sharedBlobBuffer, out long l0, out long l1);
                long cL0 = 0, cL1 = 0;
                if (schema.ColCommunityLabels != "NULL")
                    ReadBitmask(reader, 14, sharedBlobBuffer, out cL0, out cL1);

                (long combinedL0, long combinedL1) = CombineLabelBitmasks(l0, l1, cL0, cL1, advanced.LabelMatchMode);
                if ((combinedL0 & plan.ExL0) != 0 || (combinedL1 & plan.ExL1) != 0)
                    return false;
            }

            if ((plan.ExT0 != 0 || plan.ExT1 != 0) && schema.ColTags != "NULL")
            {
                ReadBitmask(reader, 13, sharedBlobBuffer, out long t0, out long t1);
                if ((t0 & plan.ExT0) != 0 || (t1 & plan.ExT1) != 0)
                    return false;
            }

            return true;
        }

        public static LevelItem ReadLevelItem(
            SqliteDataReader reader,
            long id,
            HashSet<long>? savedLevels,
            HashSet<long>? heartedLevels,
            HashSet<long>? playlistLevels,
            Dictionary<string, string> creatorCache,
            DateCache dateCache,
            Dictionary<string, string> nameCache)
        {
            bool isSaved = savedLevels != null && savedLevels.Contains(id);
            bool isHearted = heartedLevels != null && heartedLevels.Contains(id);
            bool isPlaylisted = playlistLevels != null && playlistLevels.Contains(id);

            string savedStr = "";
            if (isSaved) savedStr += "✓";
            if (isHearted) savedStr += (savedStr.Length > 0 ? " ♥" : "♥");
            if (isPlaylisted) savedStr += (savedStr.Length > 0 ? " ▶" : "▶");

            string creator = ReadPooledString(reader, 1, creatorCache, "Unknown");
            string levelName = ReadPooledString(reader, 2, nameCache, "Unknown");

            int gameInt = reader.IsDBNull(3) ? -1 : reader.GetInt32(3);
            string gameStr = gameInt switch
            {
                0 => "LBP1",
                1 => "LBP2",
                2 => "LBP3",
                _ => "Unk"
            };

            string date = !reader.IsDBNull(4) ? dateCache.Resolve(reader, 4) : "Unknown";

            return new LevelItem
            {
                Id = id,
                Saved = savedStr,
                Creator = creator,
                LevelName = levelName,
                Game = gameStr,
                Date = date,
                Description = null,
                Plays = reader.IsDBNull(5) ? 0 : reader.GetInt32(5),
                Clears = reader.IsDBNull(6) ? 0 : reader.GetInt32(6),
                Hearts = reader.IsDBNull(7) ? 0 : reader.GetInt32(7),
                Genre = reader.IsDBNull(8) ? "Unknown" : (reader.GetFieldType(8) == typeof(long) ? _intToGenreMap.GetValueOrDefault(reader.GetInt32(8), "Unknown") : MapGenreToString(reader.GetValue(8))),
                Hash = null,
                IconHash = null,
                IsMmPick = !reader.IsDBNull(11) && reader.GetBoolean(11),
                LabelsBlob = null,
                TagsBlob = null,
                CommunityLabelsBlob = null,
                IsLocked = !reader.IsDBNull(15) && reader.GetBoolean(15),
                IsSubLevel = !reader.IsDBNull(16) && reader.GetBoolean(16),
                IsShareable = reader.IsDBNull(17) || reader.GetBoolean(17),
                Yays = reader.FieldCount > 18 ? (reader.IsDBNull(18) ? 0 : reader.GetInt32(18)) : 0
            };
        }

        public static string GetHashString(object val)
        {
            if (val is byte[] bytes) return Convert.ToHexStringLower(bytes);
            return val?.ToString() ?? string.Empty;
        }

        private static string ReadPooledString(SqliteDataReader reader, int colIndex, Dictionary<string, string> cache, string fallback)
        {
            if (reader.IsDBNull(colIndex)) return fallback;

            int len = (int)reader.GetChars(colIndex, 0, null, 0, 0);
            char[] buffer = System.Buffers.ArrayPool<char>.Shared.Rent(len);
            try
            {
                reader.GetChars(colIndex, 0, buffer, 0, len);
                var span = buffer.AsSpan(0, len);

                var altCache = cache.GetAlternateLookup<ReadOnlySpan<char>>();
                if (altCache.TryGetValue(span, out var cached) && cached != null)
                {
                    return cached;
                }

                string value = new(span);
                cache[value] = value;
                return value;
            }
            finally
            {
                System.Buffers.ArrayPool<char>.Shared.Return(buffer);
            }
        }

        private static void ReadBitmask(SqliteDataReader reader, int colIndex, byte[] sharedBlobBuffer, out long mask0, out long mask1)
        {
            mask0 = 0;
            mask1 = 0;
            if (reader.IsDBNull(colIndex)) return;

            long bytesRead = reader.GetBytes(colIndex, 0, sharedBlobBuffer, 0, 256);
            int len = (int)bytesRead;
            if (len >= 8)
            {
                mask0 = (long)System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(sharedBlobBuffer.AsSpan(len - 8, 8));
                int remaining = len - 8;
                if (remaining > 0)
                {
                    Span<byte> temp = stackalloc byte[8];
                    sharedBlobBuffer.AsSpan(0, remaining).CopyTo(temp.Slice(8 - remaining));
                    mask1 = (long)System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(temp);
                }
            }
            else if (len > 0)
            {
                Span<byte> temp = stackalloc byte[8];
                sharedBlobBuffer.AsSpan(0, len).CopyTo(temp.Slice(8 - len));
                mask0 = (long)System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(temp);
            }
        }

        private static (long combined0, long combined1) CombineLabelBitmasks(long l0, long l1, long cL0, long cL1, int labelMatchMode)
        {
            if (labelMatchMode == 1) return (l0, l1);
            if (labelMatchMode == 2) return (cL0, cL1);
            return (l0 | cL0, l1 | cL1);
        }

        private static (long m0, long m1) BuildLabelBitmask(IEnumerable<string> labels)
        {
            long m0 = 0, m1 = 0;
            var labelTags = LabelParser.GetTags();
            foreach (var label in labels)
            {
                for (int i = 0; i < labelTags.Count; i++)
                {
                    if (labelTags[i] == label)
                    {
                        if (i < 64) m0 |= (1L << i); else m1 |= (1L << (i - 64));
                        break;
                    }
                }
            }
            return (m0, m1);
        }

        private static (long m0, long m1) BuildTagBitmask(IEnumerable<string> tags)
        {
            long m0 = 0, m1 = 0;
            foreach (var tag in tags)
            {
                if (_tagToIndexMap.TryGetValue(tag, out int i) && i >= 0)
                {
                    if (i < 64) m0 |= (1L << i); else m1 |= (1L << (i - 64));
                }
            }
            return (m0, m1);
        }

        private static void AppendHashCondition(StringBuilder queryBuilder, List<SqliteParameter> parameters, string colHash, string pfx, string keyword)
        {
            string hexStr = keyword.Trim();
            byte[]? hashBytes = null;
            try { if (hexStr.Length == 40) hashBytes = Convert.FromHexString(hexStr); } catch { }

            if (hashBytes != null)
            {
                queryBuilder.Append($"({pfx}{colHash} = @searchHashVal OR {pfx}{colHash} = @searchHashStr) ");
                parameters.Add(new SqliteParameter("@searchHashVal", hashBytes));
                parameters.Add(new SqliteParameter("@searchHashStr", hexStr.ToLowerInvariant()));
            }
            else
            {
                queryBuilder.Append($"{pfx}{colHash} = @searchHashVal ");
                parameters.Add(new SqliteParameter("@searchHashVal", hexStr.ToLowerInvariant()));
            }
        }

        private static string BuildFtsMatchTerm(string keyword, bool exact)
        {
            if (exact) return $"\"{SanitizeFts(keyword)}\"*";

            var words = keyword.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var safeWords = new List<string>(words.Length);
            foreach (var w in words)
            {
                // Skip tokens that sanitize away to nothing; an empty term would make
                // the whole AND match zero rows even when other tokens are valid.
                string sanitized = SanitizeFts(w);
                if (string.IsNullOrWhiteSpace(sanitized)) continue;
                safeWords.Add($"\"{sanitized}\"*");
            }
            // If every token was stripped to nothing, fall back to a prefix query on the
            // empty string, which is valid FTS5 syntax yet matches no rows.
            if (safeWords.Count == 0) return "\"\"*";
            return string.Join(" AND ", safeWords);
        }

        private static void BuildFtsSearchCondition(StringBuilder query, List<SqliteParameter> parameters, string keyword, bool exact, bool searchDesc)
        {
            string matchTerm = BuildFtsMatchTerm(keyword, exact);
            if (!searchDesc) matchTerm = $"{{name npHandle}} : ({matchTerm})";
            query.Append("slot_fts MATCH @match");
            parameters.Add(new SqliteParameter("@match", matchTerm));
        }

        private static void AppendFtsSubquery(StringBuilder query, List<SqliteParameter> parameters, string ftsTable, string paramName, string keyword, bool exact)
        {
            string matchTerm = BuildFtsMatchTerm(keyword, exact);
            query.Append($"s.id IN (SELECT slot_id FROM {ftsTable} WHERE {ftsTable} MATCH {paramName}) ");
            parameters.Add(new SqliteParameter(paramName, matchTerm));
        }

        private static void AppendLikeSubquery(StringBuilder query, List<SqliteParameter> parameters, string table, string paramTag, string keyword, bool exact)
        {
            if (exact)
            {
                query.Append($"s.id IN (SELECT slot_id FROM {table} WHERE npHandle LIKE @k{paramTag} ESCAPE '\\') ");
                parameters.Add(new SqliteParameter($"@k{paramTag}", $"%{EscapeLike(keyword)}%"));
            }
            else
            {
                var words = keyword.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var conds = new List<string>(words.Length);
                for (int i = 0; i < words.Length; i++)
                {
                    conds.Add($"npHandle LIKE @w{paramTag}{i} ESCAPE '\\'");
                    parameters.Add(new SqliteParameter($"@w{paramTag}{i}", $"%{EscapeLike(words[i])}%"));
                }
                query.Append($"s.id IN (SELECT slot_id FROM {table} WHERE " + string.Join(" AND ", conds) + ") ");
            }
        }

        private static void BuildSearchCondition(StringBuilder query, List<SqliteParameter> parameters, string colDesc, string keyword, bool exact, bool searchDesc)
        {
            bool hasDesc = searchDesc && colDesc != "NULL";

            if (exact)
            {
                string cond = hasDesc ? $"(name LIKE @k ESCAPE '\\' OR npHandle LIKE @k ESCAPE '\\' OR {colDesc} LIKE @k ESCAPE '\\')" : "(name LIKE @k ESCAPE '\\' OR npHandle LIKE @k ESCAPE '\\')";
                query.Append(cond);
                parameters.Add(new SqliteParameter("@k", $"%{EscapeLike(keyword)}%"));
            }
            else
            {
                var words = keyword.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var conds = new List<string>(words.Length);

                for (int i = 0; i < words.Length; i++)
                {
                    conds.Add(hasDesc ? $"(name LIKE @w{i} ESCAPE '\\' OR npHandle LIKE @w{i} ESCAPE '\\' OR {colDesc} LIKE @w{i} ESCAPE '\\')" : $"(name LIKE @w{i} ESCAPE '\\' OR npHandle LIKE @w{i} ESCAPE '\\')");
                    parameters.Add(new SqliteParameter($"@w{i}", $"%{EscapeLike(words[i])}%"));
                }

                query.Append(string.Join(" AND ", conds));
            }
        }

        private static void BuildFilters(
            StringBuilder query,
            List<SqliteParameter> parameters,
            DatabaseSchemaInfo schema,
            int gameFilter,
            string? genreFilter,
            string pfx,
            AdvancedSearchCriteria advanced,
            bool useFtsForTags)
        {
            if (gameFilter > 0 && schema.ColGame != "NULL")
            {
                query.Append($" AND {pfx}{schema.ColGame} = @game");
                parameters.Add(new SqliteParameter("@game", gameFilter - 1));
            }

            if (genreFilter != "All Genres" && !string.IsNullOrEmpty(genreFilter) && schema.ColGenre != "NULL")
            {
                int genreId = MapGenreToInt(genreFilter);
                if (genreId != 0)
                {
                    query.Append($" AND ({pfx}{schema.ColGenre} = @genreInt OR {pfx}{schema.ColGenre} = @genreStr)");
                    parameters.Add(new SqliteParameter("@genreInt", genreId));
                    parameters.Add(new SqliteParameter("@genreStr", genreFilter));
                }
                else
                {
                    query.Append($" AND {pfx}{schema.ColGenre} = @genreStr");
                    parameters.Add(new SqliteParameter("@genreStr", genreFilter));
                }
            }

            if (advanced.MinPlays > 0 && schema.ColPlay != "NULL")
            {
                query.Append($" AND {pfx}{schema.ColPlay} >= @minPlays");
                parameters.Add(new SqliteParameter("@minPlays", advanced.MinPlays));
            }

            if (advanced.MinHeartPercentage > 0 && schema.ColHeart != "NULL" && schema.ColPlay != "NULL")
            {
                query.Append($" AND {pfx}{schema.ColPlay} > 0 AND {pfx}{schema.ColHeart} >= ({pfx}{schema.ColPlay} * @heartRatio)");
                parameters.Add(new SqliteParameter("@heartRatio", advanced.MinHeartPercentage / 100.0));
            }

            if (advanced.MinYayPercentage > 0 && schema.ColYays != "NULL" && schema.ColPlay != "NULL")
            {
                query.Append($" AND {pfx}{schema.ColPlay} > 0 AND {pfx}{schema.ColYays} >= ({pfx}{schema.ColPlay} * @yayRatio)");
                parameters.Add(new SqliteParameter("@yayRatio", advanced.MinYayPercentage / 100.0));
            }

            if (advanced.MinClearPercentage > 0 && schema.ColCompletion != "NULL" && schema.ColPlay != "NULL")
            {
                query.Append($" AND {pfx}{schema.ColPlay} > 0 AND {pfx}{schema.ColCompletion} >= ({pfx}{schema.ColPlay} * @minClearRatio)");
                parameters.Add(new SqliteParameter("@minClearRatio", advanced.MinClearPercentage / 100.0));
            }

            if (advanced.MaxClearPercentage < 100 && schema.ColCompletion != "NULL" && schema.ColPlay != "NULL")
            {
                query.Append($" AND ({pfx}{schema.ColPlay} = 0 OR {pfx}{schema.ColCompletion} <= ({pfx}{schema.ColPlay} * @maxClearRatio))");
                parameters.Add(new SqliteParameter("@maxClearRatio", advanced.MaxClearPercentage / 100.0));
            }

            if (advanced.MinHearts > 0 && schema.ColHeart != "NULL")
            {
                query.Append($" AND {pfx}{schema.ColHeart} >= @minHearts");
                parameters.Add(new SqliteParameter("@minHearts", advanced.MinHearts));
            }

            if (advanced.MaxHearts > 0 && schema.ColHeart != "NULL")
            {
                query.Append($" AND {pfx}{schema.ColHeart} <= @maxHearts");
                parameters.Add(new SqliteParameter("@maxHearts", advanced.MaxHearts));
            }

            if (advanced.MaxPlays > 0 && schema.ColPlay != "NULL")
            {
                query.Append($" AND {pfx}{schema.ColPlay} <= @maxPlays");
                parameters.Add(new SqliteParameter("@maxPlays", advanced.MaxPlays));
            }

            if (advanced.IsTeamPick && !useFtsForTags)
            {
                if (schema.ColMmPick != "NULL")
                    query.Append($" AND {pfx}{schema.ColMmPick} = 1");
                else if (schema.HasTagsFtsTable)
                    query.Append($" AND {pfx}id IN (SELECT rowid FROM slot_tags_fts WHERE slot_tags_fts MATCH '\"MM_PICK\"')");
            }

            if (advanced.RequireLocked && schema.ColInitiallyLocked != "NULL")
                query.Append($" AND {pfx}{schema.ColInitiallyLocked} = 1");

            if (advanced.RequireSubLevel && schema.ColIsSubLevel != "NULL")
                query.Append($" AND {pfx}{schema.ColIsSubLevel} = 1");

            if (advanced.RequireShareable && schema.ColShareable != "NULL")
                query.Append($" AND {pfx}{schema.ColShareable} = 1");

            if (advanced.ExcludeTeamPick)
            {
                if (schema.ColMmPick != "NULL")
                    query.Append($" AND ({pfx}{schema.ColMmPick} = 0 OR {pfx}{schema.ColMmPick} IS NULL)");
                else if (schema.HasTagsFtsTable)
                    query.Append($" AND {pfx}id NOT IN (SELECT rowid FROM slot_tags_fts WHERE slot_tags_fts MATCH '\"MM_PICK\"')");
            }

            if (advanced.ExcludeLocked && schema.ColInitiallyLocked != "NULL")
                query.Append($" AND {pfx}{schema.ColInitiallyLocked} = 0");

            if (advanced.ExcludeSubLevels && schema.ColIsSubLevel != "NULL")
                query.Append($" AND {pfx}{schema.ColIsSubLevel} = 0");

            if (advanced.ExcludeShareable && schema.ColShareable != "NULL")
                query.Append($" AND {pfx}{schema.ColShareable} = 0");
        }

        private static void AppendExcludedHandles(StringBuilder query, List<SqliteParameter> parameters, DatabaseSchemaInfo schema, string pfx, AdvancedSearchCriteria advanced)
        {
            if (!string.IsNullOrWhiteSpace(advanced.ExcludedCreators))
            {
                var creators = advanced.ExcludedCreators.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (creators.Length > 0)
                {
                    var creatorParams = AddInParameters(parameters, "@excr", creators);
                    query.Append($" AND {pfx}npHandle NOT IN ({string.Join(", ", creatorParams)})");
                }
            }

            if (schema.HasContribsTable && !string.IsNullOrWhiteSpace(advanced.ExcludedContributors))
            {
                var contribs = advanced.ExcludedContributors.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (contribs.Length > 0)
                {
                    var contribParams = AddInParameters(parameters, "@excontrib", contribs);
                    query.Append($" AND NOT EXISTS (SELECT 1 FROM level_contributors c WHERE c.slot_id = {pfx}id AND c.npHandle IN ({string.Join(", ", contribParams)}))");
                }
            }

            if (schema.HasObjectContribsTable && !string.IsNullOrWhiteSpace(advanced.ExcludedObjectContributors))
            {
                var objContribs = advanced.ExcludedObjectContributors.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (objContribs.Length > 0)
                {
                    var objContribParams = AddInParameters(parameters, "@exobjcontrib", objContribs);
                    query.Append($" AND NOT EXISTS (SELECT 1 FROM object_contributors oc WHERE oc.slot_id = {pfx}id AND oc.npHandle IN ({string.Join(", ", objContribParams)}))");
                }
            }
        }

        private static List<string> AddInParameters(List<SqliteParameter> parameters, string prefix, string[] values)
        {
            var names = new List<string>(values.Length);
            for (int i = 0; i < values.Length; i++)
            {
                string paramName = $"{prefix}{i}";
                names.Add(paramName);
                parameters.Add(new SqliteParameter(paramName, values[i]));
            }
            return names;
        }

        private static bool TryNormalizeUnixSeconds(long raw, out long unixSeconds)
        {
            unixSeconds = raw > 9999999999L ? raw / 1000L : raw;
            return unixSeconds >= MinUnixSeconds && unixSeconds <= MaxUnixSeconds;
        }

        private static bool TryReadUnixSeconds(SqliteDataReader reader, int colIndex, out long unixSeconds)
        {
            if (reader.GetFieldType(colIndex) == typeof(long))
            {
                return TryNormalizeUnixSeconds(reader.GetInt64(colIndex), out unixSeconds);
            }

            try
            {
                long raw = Convert.ToInt64(reader.GetValue(colIndex));
                return TryNormalizeUnixSeconds(raw, out unixSeconds);
            }
            catch (Exception ex)
            {
                LogManager.Log("DatabaseQueryBuilder.TryReadUnixSeconds", ex);
                unixSeconds = 0;
                return false;
            }
        }

        private static int MapGenreToInt(string genreName) =>
            _genreToIntMap.TryGetValue(genreName, out int id) ? id : 0;

        private static string MapGenreToString(object val)
        {
            if (val == null || val is DBNull) return "Unknown";
            int id = -1;

            if (val is long l) id = (int)l;
            else if (val is string s)
            {
                if (int.TryParse(s, out int i)) id = i;
                else return s;
            }

            return _intToGenreMap.TryGetValue(id, out string? name) ? name : "Unknown";
        }
    }
}
