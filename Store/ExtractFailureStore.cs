using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using MediaBrowser.Controller.Entities;
using MediaInfoKeeper.Common;
using MediaInfoKeeper.Options;

namespace MediaInfoKeeper.Store {
    /// <summary>
    ///     媒体信息提取失败记录。持久化到插件数据目录的 extract-failures.json，
    ///     同一条目（按路径去重，路径为空时按内部 ID）只保留一条，累计失败次数；
    ///     提取成功后自动移除。所有操作线程安全且不抛异常，不影响提取主流程。
    /// </summary>
    public static class ExtractFailureStore {
        public const string FileName = "extract-failures.json";

        private const int MaxRecords = 500;

        private static readonly object Sync = new();

        private static readonly JsonSerializerOptions JsonOptions = new() {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        // null 表示尚未从磁盘加载。
        private static List<ExtractFailureRecord> records;

        public static string FilePath =>
            Path.Combine(MediaInfoOptions.GetDefaultMediaInfoJsonRootFolder(), FileName);

        public sealed class ExtractFailureRecord {
            public long InternalId { get; set; }

            public string Name { get; set; }

            public string Path { get; set; }

            public string Source { get; set; }

            public string Reason { get; set; }

            public int FailureCount { get; set; }

            public DateTimeOffset FirstFailedAt { get; set; }

            public DateTimeOffset LastFailedAt { get; set; }
        }

        /// <summary>记录一次提取失败；同一条目已存在时更新原因、次数与最后失败时间。</summary>
        public static void RecordFailure(BaseItem item, string source, string reason) {
            if (item == null) return;

            try {
                lock (Sync) {
                    var list = LoadInsideLock();
                    var now = ConfiguredDateTime.NowOffset;
                    var existing = list.FirstOrDefault(record => Matches(record, item));
                    if (existing == null) {
                        existing = new ExtractFailureRecord {
                            FirstFailedAt = now,
                            FailureCount = 0
                        };
                        list.Add(existing);
                    }

                    existing.InternalId = item.InternalId;
                    existing.Name = item.FileName ?? item.Name ?? item.Path;
                    existing.Path = item.Path;
                    existing.Source = source;
                    existing.Reason = string.IsNullOrWhiteSpace(reason)
                        ? "提取失败"
                        : Regex.Replace(reason.Trim(), @"(https?://[^\s?]+)\?[^\s]*", "$1");
                    existing.FailureCount++;
                    existing.LastFailedAt = now;

                    TrimInsideLock(list, existing);
                    SaveInsideLock(list);
                }
            }
            catch (Exception ex) {
                Plugin.SharedLogger?.Warn("提取失败记录写入失败: {0}", ex.Message);
            }
        }

        /// <summary>提取成功后移除该条目的失败记录；无记录时不写文件。</summary>
        public static void RecordSuccess(BaseItem item) {
            if (item == null) return;

            try {
                lock (Sync) {
                    var list = LoadInsideLock();
                    if (list.RemoveAll(record => Matches(record, item)) > 0) SaveInsideLock(list);
                }
            }
            catch (Exception ex) {
                Plugin.SharedLogger?.Warn("提取失败记录移除失败: {0}", ex.Message);
            }
        }

        /// <summary>获取全部失败记录，按最后失败时间倒序。</summary>
        public static List<ExtractFailureRecord> GetAll() {
            try {
                lock (Sync) {
                    return LoadInsideLock()
                        .OrderByDescending(record => record.LastFailedAt)
                        .ToList();
                }
            }
            catch (Exception ex) {
                Plugin.SharedLogger?.Warn("提取失败记录读取失败: {0}", ex.Message);
                return new List<ExtractFailureRecord>();
            }
        }

        /// <summary>清空全部失败记录，返回被清除的条数。</summary>
        public static int Clear() {
            try {
                lock (Sync) {
                    var list = LoadInsideLock();
                    var cleared = list.Count;
                    list.Clear();
                    SaveInsideLock(list);
                    return cleared;
                }
            }
            catch (Exception ex) {
                Plugin.SharedLogger?.Warn("提取失败记录清空失败: {0}", ex.Message);
                return 0;
            }
        }

        private static bool Matches(ExtractFailureRecord record, BaseItem item) {
            if (!string.IsNullOrEmpty(record.Path) && !string.IsNullOrEmpty(item.Path))
                return string.Equals(record.Path, item.Path, StringComparison.Ordinal);

            return record.InternalId > 0 && record.InternalId == item.InternalId;
        }

        private static void TrimInsideLock(List<ExtractFailureRecord> list, ExtractFailureRecord keep) {
            if (list.Count <= MaxRecords) return;

            var removable = list
                .Where(record => !ReferenceEquals(record, keep))
                .OrderBy(record => record.LastFailedAt)
                .Take(list.Count - MaxRecords)
                .ToList();
            foreach (var record in removable) list.Remove(record);
        }

        private static List<ExtractFailureRecord> LoadInsideLock() {
            if (records != null) return records;

            records = new List<ExtractFailureRecord>();
            try {
                var path = FilePath;
                if (!File.Exists(path)) return records;

                var json = File.ReadAllText(path);
                if (string.IsNullOrWhiteSpace(json)) return records;

                var loaded = JsonSerializer.Deserialize<List<ExtractFailureRecord>>(json, JsonOptions);
                if (loaded != null) records = loaded.Where(record => record != null).ToList();
            }
            catch (Exception ex) {
                Plugin.SharedLogger?.Warn("提取失败记录文件解析失败，将备份后重新开始: {0}", ex.Message);
                try {
                    var path = FilePath;
                    if (File.Exists(path))
                        File.Move(path,
                            path + ".bak-" + ConfiguredDateTime.Now.ToString("yyyyMMddHHmmss"), true);
                }
                catch {
                    // 备份失败不阻塞记录功能，后续保存会覆盖损坏文件。
                }

                records = new List<ExtractFailureRecord>();
            }

            return records;
        }

        private static void SaveInsideLock(List<ExtractFailureRecord> list) {
            var path = FilePath;
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            var tempPath = path + ".tmp";
            File.WriteAllText(tempPath, JsonSerializer.Serialize(list, JsonOptions));
            File.Move(tempPath, path, true);
        }
    }
}
