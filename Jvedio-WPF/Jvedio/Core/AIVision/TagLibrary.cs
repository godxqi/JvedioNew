using Jvedio.Core.DataBase;
using Jvedio.Core.Global;
using Jvedio.Entity;
using Jvedio.Entity.CommonSQL;
using Jvedio.Mapper;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using static Jvedio.App;

namespace Jvedio.Core.AIVision
{
    /// <summary>
    /// 类别与种子标签库管理：批量导入 JAVBus 种子标签，写入视频类别（metadata.Genre），
    /// 以及迁移旧版 AI 标签关联。
    /// </summary>
    public static class TagLibrary
    {
        private static readonly object _dbLock = new object();
        private static bool _schemaEnsured;

        /// <summary>在全局 DB 锁内执行写库操作，避免与 AI 批次事务交错。</summary>
        internal static T RunInDbLock<T>(Func<T> func)
        {
            lock (_dbLock) {
                return func();
            }
        }

        /// <summary>旧库升级：metadata_ai_genre 缺少 Model/UpdatedAt 时按需补列。</summary>
        private static void EnsureAiGenreSchema()
        {
            if (_schemaEnsured)
                return;
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var cols = MapperManager.metaDataMapper.Select("PRAGMA table_info(metadata_ai_genre)");
            if (cols != null) {
                foreach (var row in cols) {
                    if (row.ContainsKey("name") && row["name"] != null)
                        names.Add(row["name"].ToString());
                }
            }
            if (!names.Contains("Model"))
                MapperManager.metaDataMapper.ExecuteNonQuery(
                    "ALTER TABLE metadata_ai_genre ADD COLUMN Model VARCHAR(100);");
            if (!names.Contains("UpdatedAt"))
                MapperManager.metaDataMapper.ExecuteNonQuery(
                    "ALTER TABLE metadata_ai_genre ADD COLUMN UpdatedAt VARCHAR(30);");
            _schemaEnsured = true;
        }

        /// <summary>
        /// 批量导入：把一批原始标签归一化后，在事务中用多值 INSERT 写入（未命中的才插），
        /// 再按 TagName 回查 TagID。返回 规范名 => TagID。
        /// </summary>
        public static Dictionary<string, long> EnsureTagsBulk(IEnumerable<string> rawTags)
        {
            var result = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            if (rawTags == null)
                return result;

            lock (_dbLock) {
                var existing = MapperManager.tagStampMapper.SelectList().ToList();
                var byCanonical = new Dictionary<string, TagStamp>(StringComparer.OrdinalIgnoreCase);
                foreach (var t in existing) {
                    if (string.IsNullOrWhiteSpace(t.TagName))
                        continue;
                    byCanonical[TagAlias.Canonicalize(t.TagName)] = t;
                }

                var toInsert = new List<string>();
                var toInsertSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string raw in rawTags) {
                    if (string.IsNullOrWhiteSpace(raw))
                        continue;
                    string canonical = TagAlias.Canonicalize(raw);
                    if (result.ContainsKey(canonical))
                        continue;
                    if (byCanonical.TryGetValue(canonical, out TagStamp hit)) {
                        result[canonical] = hit.TagID;
                    } else if (toInsertSet.Add(canonical)) {
                        toInsert.Add(canonical);
                    }
                }

                if (toInsert.Count == 0)
                    return result;

                var mapper = MapperManager.tagStampMapper;
                var inserted = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                mapper.ExecuteNonQuery("BEGIN TRANSACTION;");
                try {
                    // 分块单条多值 INSERT，避免 SQL 过长
                    for (int i = 0; i < toInsert.Count; i += 500) {
                        var chunk = toInsert.Skip(i).Take(500).ToList();
                        string values = string.Join(",",
                            chunk.Select(n => $"('{n.Replace("'", "''")}')"));
                        int affected = mapper.ExecuteNonQuery(
                            $"INSERT INTO common_tagstamp (TagName) VALUES {values}");
                        if (affected < 0)
                            throw new InvalidOperationException("批量导入标签失败");

                        string inList = string.Join(",",
                            chunk.Select(n => $"'{n.Replace("'", "''")}'"));
                        var rows = mapper.Select(
                            $"select TagID, TagName from common_tagstamp where TagName in ({inList})");
                        if (rows != null) {
                            foreach (var row in rows) {
                                string name = row.ContainsKey("TagName") ? row["TagName"]?.ToString() : null;
                                long id = row.ContainsKey("TagID") ? Convert.ToInt64(row["TagID"]) : 0;
                                if (!string.IsNullOrEmpty(name) && id > 0)
                                    inserted[TagAlias.Canonicalize(name)] = id;
                            }
                        }
                    }
                    if (inserted.Count < toInsert.Count)
                        throw new InvalidOperationException(
                            $"批量导入标签数量不符: 期望 {toInsert.Count}，实际 {inserted.Count}");
                    mapper.ExecuteNonQuery("COMMIT;");
                } catch {
                    mapper.ExecuteNonQuery("ROLLBACK;");
                    throw;
                }

                var stamps = new List<TagStamp>();
                foreach (string name in toInsert) {
                    long id = inserted[name];
                    result[name] = id;
                    stamps.Add(new TagStamp { TagID = id, TagName = name });
                }
                foreach (var stamp in stamps)
                    Jvedio.Entity.CommonSQL.TagStamp.TagStamps?.Add(stamp);
                Logger.Info($"[AIVision] 批量导入标签 {toInsert.Count} 个");
            }
            return result;
        }

        /// <summary>
        /// 把一批「类别」归一化后写入 metadata.Genre（\x07 分隔，与侧边栏类别过滤一致），
        /// 保留已有值、去重。这是可点击分类过滤的来源字段。
        /// </summary>
        public static List<string> EnsureGenres(long dataID, IEnumerable<string> categories)
        {
            if (categories == null)
                return new List<string>();
            lock (_dbLock) {
                var existingNames = GetExistingNames();
                var names = MapToExistingNames(CanonicalizeList(categories), existingNames);
                if (names.Count == 0)
                    return names;

                var existing = new List<string>();
                try {
                    string cur = MapperManager.metaDataMapper
                        .SelectOne(new SuperUtils.Framework.ORM.Wrapper.SelectWrapper<MetaData>().Eq("DataID", dataID))
                        ?.Genre;
                    if (!string.IsNullOrEmpty(cur))
                        existing = MapToExistingNames(
                            CanonicalizeList(cur.Split(SuperUtils.Values.ConstValues.Separator)), existingNames);
                } catch { }

                foreach (string n in names)
                    if (!existing.Any(e => string.Equals(e, n, StringComparison.OrdinalIgnoreCase)))
                        existing.Add(n);

                string genre = string.Join(SuperUtils.Values.ConstValues.Separator.ToString(), existing);
                int updated = MapperManager.metaDataMapper.ExecuteNonQuery(
                    $"update metadata set Genre='{genre.Replace("'", "''")}' where DataID={dataID}");
                if (updated <= 0)
                    throw new InvalidOperationException($"写入视频类别失败: {dataID}");
                return names;
            }
        }

        private static readonly object _existingNamesLock = new object();
        private static Dictionary<string, string> _existingNames;

        /// <summary>丢弃已有标签写法缓存，下次访问重新读取数据库。</summary>
        public static void InvalidateExistingNamesCache()
        {
            lock (_existingNamesLock) {
                _existingNames = null;
            }
        }

        /// <summary>规范名 => 库内已有写法（common_tagstamp / 所有视频的 metadata.Genre）。</summary>
        private static Dictionary<string, string> GetExistingNames()
        {
            lock (_existingNamesLock) {
                if (_existingNames != null)
                    return _existingNames;
                var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                try {
                    var stamps = MapperManager.tagStampMapper.SelectList();
                    if (stamps != null) {
                        foreach (var t in stamps) {
                            if (!string.IsNullOrWhiteSpace(t.TagName))
                                AddExistingName(map, t.TagName.Trim());
                        }
                    }
                    var rows = MapperManager.metaDataMapper.Select(
                        "select Genre from metadata where Genre is not null and Genre!=''");
                    if (rows != null) {
                        foreach (var row in rows) {
                            string g = row.ContainsKey("Genre") ? row["Genre"]?.ToString() : null;
                            if (string.IsNullOrEmpty(g))
                                continue;
                            foreach (string part in g.Split(SuperUtils.Values.ConstValues.Separator)) {
                                if (!string.IsNullOrWhiteSpace(part))
                                    AddExistingName(map, part.Trim());
                            }
                        }
                    }
                } catch (Exception ex) {
                    Logger.Error($"[AIVision] 读取已有标签失败: {ex.Message}");
                }
                _existingNames = map;
                return map;
            }
        }

        private static void AddExistingName(Dictionary<string, string> map, string name)
        {
            string canonical = TagAlias.Canonicalize(name);
            if (string.IsNullOrWhiteSpace(canonical))
                return;
            if (!map.ContainsKey(canonical))
                map[canonical] = name;
            // 库内已有规范写法时优先用规范写法，避免把繁体/异体写法扩散出去
            if (string.Equals(name, canonical, StringComparison.OrdinalIgnoreCase))
                map[canonical] = canonical;
        }

        /// <summary>规范名映射到库内已有写法；库内没有的保持规范名。</summary>
        private static List<string> MapToExistingNames(IEnumerable<string> canonicalNames,
            Dictionary<string, string> existingNames)
        {
            var list = new List<string>();
            foreach (string n in canonicalNames) {
                string mapped = existingNames.TryGetValue(n, out string spell) ? spell : n;
                if (!list.Any(x => string.Equals(x, mapped, StringComparison.OrdinalIgnoreCase)))
                    list.Add(mapped);
            }
            return list;
        }

        private static List<string> CanonicalizeList(IEnumerable<string> categories)
        {
            if (categories == null)
                return new List<string>();
            return categories
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Select(c => TagAlias.Canonicalize(c.Trim()))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        /// <summary>
        /// AI 识别写入类别：站点类别（JAVBus，可信）保留合并；视觉类别用本次结果覆盖上次视觉结果
        /// （上次记录在 metadata_ai_genre，本次不再出现的视觉类别会从 Genre 中移除）。
        /// 类别优先复用库内已有写法。返回本次确认的类别（站点 + 视觉）。
        /// </summary>
        public static List<string> SetVisionGenres(long dataID,
            IEnumerable<string> siteCategories, IEnumerable<string> visionCategories,
            string model, out string finalGenre)
        {
            lock (_dbLock) {
                EnsureAiGenreSchema();
                var existingNames = GetExistingNames();
                var site = MapToExistingNames(CanonicalizeList(siteCategories), existingNames);
                var vision = MapToExistingNames(CanonicalizeList(visionCategories), existingNames);
                var visionSet = new HashSet<string>(vision, StringComparer.OrdinalIgnoreCase);

                // 上次的视觉类别
                var prevRaw = new List<string>();
                try {
                    var rows = MapperManager.metaDataMapper.Select(
                        $"select TagName from metadata_ai_genre where DataID={dataID}");
                    if (rows != null) {
                        foreach (var row in rows) {
                            string name = row.ContainsKey("TagName") ? row["TagName"]?.ToString() : null;
                            if (!string.IsNullOrWhiteSpace(name))
                                prevRaw.Add(name.Trim());
                        }
                    }
                } catch (Exception ex) {
                    Logger.Error($"[AIVision] 读取上次视觉类别失败: {ex.Message}");
                }
                var previousVision = new HashSet<string>(
                    MapToExistingNames(CanonicalizeList(prevRaw), existingNames),
                    StringComparer.OrdinalIgnoreCase);

                var existing = new List<string>();
                try {
                    string cur = MapperManager.metaDataMapper
                        .SelectOne(new SuperUtils.Framework.ORM.Wrapper.SelectWrapper<MetaData>().Eq("DataID", dataID))
                        ?.Genre;
                    if (!string.IsNullOrEmpty(cur))
                        existing = MapToExistingNames(
                            CanonicalizeList(cur.Split(SuperUtils.Values.ConstValues.Separator)), existingNames);
                } catch { }

                // 1) 移除上次视觉类别中本次不再识别出的（站点类别、手动/迁移的类别保留）
                existing.RemoveAll(e => previousVision.Contains(e) && !visionSet.Contains(e)
                    && !site.Any(s => string.Equals(s, e, StringComparison.OrdinalIgnoreCase)));
                // 2) 追加站点类别 + 本次视觉类别
                foreach (string n in site.Concat(vision)) {
                    if (!existing.Any(e => string.Equals(e, n, StringComparison.OrdinalIgnoreCase)))
                        existing.Add(n);
                }

                string genre = string.Join(SuperUtils.Values.ConstValues.Separator.ToString(), existing);
                finalGenre = genre;

                // 3) 写库：update Genre / delete 旧记录 / insert 新记录 放进同一事务
                var mapper = MapperManager.metaDataMapper;
                mapper.ExecuteNonQuery("BEGIN TRANSACTION;");
                try {
                    int updated = mapper.ExecuteNonQuery(
                        $"update metadata set Genre='{genre.Replace("'", "''")}' where DataID={dataID}");
                    if (updated <= 0)
                        throw new InvalidOperationException($"写入视频类别失败: {dataID}");

                    int deleted = mapper.ExecuteNonQuery(
                        $"delete from metadata_ai_genre where DataID={dataID}");
                    if (deleted < 0)
                        throw new InvalidOperationException($"清理旧视觉类别失败: {dataID}");

                    if (vision.Count > 0) {
                        string now = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                        string modelEsc = (model ?? string.Empty).Replace("'", "''");
                        string values = string.Join(",", vision.Select(n =>
                            $"({dataID},'{n.Replace("'", "''")}','{modelEsc}','{now}')"));
                        int affected = mapper.ExecuteNonQuery(
                            $"insert or ignore into metadata_ai_genre (DataID,TagName,Model,UpdatedAt) values {values}");
                        if (affected < 0)
                            throw new InvalidOperationException($"记录视觉类别失败: {dataID}");
                    }
                    mapper.ExecuteNonQuery("COMMIT;");
                } catch {
                    mapper.ExecuteNonQuery("ROLLBACK;");
                    throw;
                }
                return site.Concat(vision).ToList();
            }
        }

        /// <summary>
        /// 一次性把旧版 AI 标签关联迁移到 metadata.Genre，并删除这些 AI 标签关联。
        /// 幂等；有迁移内容时先备份当前数据库。
        /// </summary>
        public static int MigrateAiTagsToGenres()
        {
            lock (_dbLock) {
                return MigrateAiTagsToGenresCore();
            }
        }

        private static int MigrateAiTagsToGenresCore()
        {
            try {
                long count = MapperManager.metaDataMapper.SelectCount(
                    "select count(*) from metadata_to_tagstamp mt " +
                    "join common_tagstamp t on t.TagID=mt.TagID where t.ExtraInfo='AI'");
                if (count <= 0)
                    return 0;

                if (!BackupDatabase())
                    return 0;

                var mapper = MapperManager.metaDataMapper;
                mapper.ExecuteNonQuery("BEGIN TRANSACTION;");

                try {
                    var rows = mapper.Select(
                        "select mt.DataID, t.TagName, m.Genre from metadata_to_tagstamp mt " +
                        "join common_tagstamp t on t.TagID=mt.TagID " +
                        "join metadata m on m.DataID=mt.DataID " +
                        "where t.ExtraInfo='AI'");
                    if (rows == null)
                        throw new InvalidOperationException("读取旧 AI 标签失败");

                    int migrated = 0;
                    foreach (var group in rows.GroupBy(r => r["DataID"])) {
                        string cur = group.First().ContainsKey("Genre")
                            ? group.First()["Genre"]?.ToString() : "";
                        var existing = string.IsNullOrEmpty(cur)
                            ? new List<string>()
                            : cur.Split(SuperUtils.Values.ConstValues.Separator)
                                .Select(s => TagAlias.Canonicalize(s.Trim()))
                                .Where(s => !string.IsNullOrWhiteSpace(s))
                                .Distinct(StringComparer.OrdinalIgnoreCase)
                                .ToList();
                        var seen = new HashSet<string>(existing, StringComparer.OrdinalIgnoreCase);
                        bool changed = false;
                        foreach (var row in group) {
                            string raw = row["TagName"]?.ToString();
                            if (string.IsNullOrWhiteSpace(raw))
                                continue;
                            string name = TagAlias.Canonicalize(raw.Trim()).Trim();
                            if (seen.Add(name)) {
                                existing.Add(name);
                                changed = true;
                            }
                        }
                        if (!changed)
                            continue;
                        string genre = string.Join(SuperUtils.Values.ConstValues.Separator.ToString(), existing);
                        int affected = mapper.ExecuteNonQuery(
                            $"update metadata set Genre='{genre.Replace("'", "''")}' where DataID={Convert.ToInt64(group.Key)}");
                        if (affected <= 0)
                            throw new InvalidOperationException($"更新视频类别失败: {group.Key}");
                        migrated++;
                    }

                    int deleted = mapper.ExecuteNonQuery(
                        "delete from metadata_to_tagstamp where TagID in " +
                        "(select TagID from common_tagstamp where ExtraInfo='AI')");
                    if (deleted < 0)
                        throw new InvalidOperationException("删除旧 AI 标签关联失败");

                    mapper.ExecuteNonQuery("COMMIT;");

                    Logger.Info($"[AIVision] 旧 AI 标签迁移完成: {migrated} 个视频, 清理 {deleted} 条关联");
                    InvalidateExistingNamesCache();
                    return migrated;
                } catch (Exception ex) {
                    mapper.ExecuteNonQuery("ROLLBACK;");
                    Logger.Error($"[AIVision] 旧 AI 标签迁移失败，已回滚: {ex.Message}");
                    return 0;
                }
            } catch (Exception ex) {
                Logger.Error($"[AIVision] 旧 AI 标签迁移失败: {ex.Message}");
                return 0;
            }
        }

        private static bool BackupDatabase()
        {
            try {
                string dbPath = SqlManager.DEFAULT_SQLITE_PATH;
                if (!File.Exists(dbPath))
                    return false;
                Directory.CreateDirectory(PathManager.BackupPath);
                string backup = Path.Combine(PathManager.BackupPath,
                    $"ai_tags_to_genre_{DateTime.Now:yyyyMMdd_HHmmss}.sqlite");
                if (File.Exists(backup))
                    backup = Path.Combine(PathManager.BackupPath,
                        $"ai_tags_to_genre_{DateTime.Now:yyyyMMdd_HHmmss_fff}.sqlite");
                MapperManager.metaDataMapper.ExecuteNonQuery(
                    $"VACUUM INTO '{backup.Replace("'", "''")}'");
                if (!File.Exists(backup) || new FileInfo(backup).Length == 0) {
                    Logger.Error("[AIVision] 迁移前备份失败，已中止迁移");
                    return false;
                }
                Logger.Info($"[AIVision] 迁移前数据库已备份: {backup}");
                return true;
            } catch (Exception ex) {
                Logger.Error($"[AIVision] 迁移前备份失败: {ex.Message}");
                return false;
            }
        }
    }
}