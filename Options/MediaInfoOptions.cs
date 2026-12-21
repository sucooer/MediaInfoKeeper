using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
using Emby.Web.GenericEdit;
using Emby.Web.GenericEdit.Common;
using Emby.Web.GenericEdit.Editors;
using Emby.Web.GenericEdit.Elements;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Model.Attributes;
using MediaBrowser.Model.GenericEdit;
using MediaInfoKeeper.Common;
using MediaInfoKeeper.Store;

namespace MediaInfoKeeper.Options {
    public class MediaInfoOptions : EditableOptionsBase {
        public override string EditorTitle => "媒体信息";

        public override string EditorDescription => string.Empty;

        [DisplayName("启用 MediaInfo 预加载")]
        [Description("播放剧集时，预加载下一集媒体信息；关闭后不再自动预加载。")]
        public bool EnableMediaInfoPrefetch { get; set; } = true;

        [DisplayName("浏览剧集提取媒体信息")]
        [Description("浏览视频或音频详情接口时，若条目没有媒体信息，则后台提取并写入 JSON。")]
        public bool ExtractMediaInfoOnItemDetail { get; set; } = false;

        [DisplayName("条目移除时删除 JSON")]
        [Description("启用后，条目移除时删除已持久化的 JSON。")]
        public bool DeleteMediaInfoJsonOnRemove { get; set; } = false;

        [DisplayName("MediaInfo JSON 存储路径模板")]
        [Description("默认保存到 Emby 的 /config/data/MediaInfoKeeper。留空时保存到媒体文件同目录。支持路径模板，详见 https://github.com/honue/MediaInfoKeeper/wiki")]
        [EditFolderPicker]
        public string MediaInfoJsonRootFolder { get; set; } = GetDefaultMediaInfoJsonRootFolder();

        [DisplayName("提取尝试次数")]
        [Description("媒体信息刷新后仍检测不到音频或视频流时的最大尝试次数，包含首次提取。")]
        [MinValue(1)]
        [MaxValue(10)]
        public int ExtractMediaInfoAttemptCount { get; set; } = 3;

        [DisplayName("提取任务并发数")]
        [Description("媒体信息提取和缩略图生成共用此并发上限，默认 1。")]
        [MinValue(1)]
        [MaxValue(20)]
        public int MaxConcurrentCount { get; set; } = 1;

        public enum ThumbnailModeOption {
            [Description("仅章节图")] Chapters,
            [Description("视频预览（BIF）")] Bif
        }

        [DisplayName("生成模式")]
        [Description("BIF 用于进度条预览，也可为章节提供图片。仅章节图按已有章节抽帧，无章节时跳过。")]
        public ThumbnailModeOption ThumbnailMode { get; set; } = ThumbnailModeOption.Chapters;

        [VisibleCondition(nameof(ThumbnailMode), ValueCondition.IsEqual, nameof(ThumbnailModeOption.Bif))]
        [DisplayName("抽帧间隔（秒）")]
        [Description("可设为 1 至 300 秒。间隔越短，预览越精细，占用空间越大。")]
        [MinValue(1)]
        [MaxValue(300)]
        public int ThumbnailIntervalSeconds { get; set; } = 10;

        [VisibleCondition(nameof(ThumbnailMode), ValueCondition.IsEqual, nameof(ThumbnailModeOption.Bif))]
        [DisplayName("保存到媒体文件夹")]
        [Description("开启后将 BIF 保存到视频或 STRM 文件旁，关闭时保存到 Emby 元数据目录。")]
        public bool SaveLocalThumbnailSets { get; set; } = false;

        [DisplayName("提取失败记录")]
        [Description("入库或手动提取失败的条目会记录在这里；同一条目去重累计次数，提取成功后自动移除。")]
        [EditMultiline(16)]
        public string ExtractFailureEntries { get; set; } = string.Empty;

        public ButtonItem ClearExtractFailuresButton { get; set; } = CreateClearExtractFailuresButton(0);

        public void Initialize() {
            var records = ExtractFailureStore.GetAll();
            ClearExtractFailuresButton = CreateClearExtractFailuresButton(records.Count);

            if (records.Count == 0) {
                ExtractFailureEntries = "暂无提取失败记录。\n入库或手动提取失败的条目会显示在这里，提取成功后自动移除。";
                return;
            }

            // GenericListItem 的 Primary/SecondaryText 在 Emby UI 中单行省略号截断，
            // 改用只读多行文本完整展示，每条记录分行列出全部字段。
            var builder = new StringBuilder();
            var shown = records.Take(100).ToList();
            for (var i = 0; i < shown.Count; i++) {
                var record = shown[i];
                if (i > 0) builder.AppendLine().AppendLine("----------------------------------------").AppendLine();
                builder.AppendLine($"【{i + 1}】{record.Name}");
                builder.AppendLine($"失败次数：{record.FailureCount} 次");
                builder.AppendLine($"首次失败：{ConfiguredDateTime.ToConfiguredOffset(record.FirstFailedAt):yyyy-MM-dd HH:mm:ss}");
                builder.AppendLine($"最后失败：{ConfiguredDateTime.ToConfiguredOffset(record.LastFailedAt):yyyy-MM-dd HH:mm:ss}");
                builder.AppendLine($"来源：{record.Source}");
                builder.AppendLine($"原因：{record.Reason}");
                builder.Append($"路径：{record.Path}");
            }

            if (records.Count > shown.Count) {
                builder.AppendLine().AppendLine();
                builder.Append($"仅显示最近 {shown.Count} 条，共 {records.Count} 条；更早的记录可在插件数据目录 extract-failures.json 中查看。");
            }

            ExtractFailureEntries = builder.ToString();
        }

        private static ButtonItem CreateClearExtractFailuresButton(int count) {
            return new ButtonItem("清空失败记录") {
                Caption = $"清空失败记录（{count}）",
                CommandId = "mediaInfo.clearExtractFailures",
                Icon = IconNames.delete,
                ConfirmationPrompt = "确定要清空全部提取失败记录吗？此操作不可恢复。"
            };
        }

        public override IEditObjectContainer CreateEditContainer() {
            var container = (EditObjectContainer)base.CreateEditContainer();
            var root = container.EditorRoot;
            if (root?.EditorItems == null || root.EditorItems.Length == 0) return container;

            foreach (var item in root.EditorItems) {
                if (item is EditorText text &&
                    string.Equals(item.Name ?? item.Id, nameof(ExtractFailureEntries), StringComparison.OrdinalIgnoreCase)) {
                    text.IsReadOnly = true;
                    text.MultiLine = true;
                    text.LineCount = 16;
                    text.AllowEmpty = true;
                }
            }

            static bool IsThumbnailSetting(EditorBase item) =>
                (item.Name ?? item.Id) is nameof(ThumbnailMode) or nameof(ThumbnailIntervalSeconds) or nameof(SaveLocalThumbnailSets);

            static bool IsExtractFailureSetting(EditorBase item) =>
                (item.Name ?? item.Id) is nameof(ExtractFailureEntries) or nameof(ClearExtractFailuresButton);

            root.EditorItems = new EditorBase[] {
                new EditorGroup("媒体信息提取",
                    root.EditorItems.Where(item => !IsThumbnailSetting(item) && !IsExtractFailureSetting(item)).ToArray(),
                    "group1", root.Id, null) {
                    Description = "插件会持续监听 .strm 文件内容变更，并阻止 Emby 系统 ffprobe/ffmpeg 运行；插件提取媒体信息或生成缩略图时按需放行。"
                },
                new EditorGroup("提取失败记录", root.EditorItems.Where(IsExtractFailureSetting).ToArray(), "group2", root.Id, null) {
                    Description = "入库与手动提取失败的条目记录在此（名称 / 原因 / 时间 / 次数）；同一条目去重累计，提取成功后自动移除，可一键清空。"
                },
                new EditorGroup("视频缩略图", root.EditorItems.Where(IsThumbnailSetting).ToArray(), "group3", root.Id, null) {
                    Description = "右键生成和入库自动生成共用以下设置。已有 BIF 会直接复用，不会重新抽帧或迁移文件。"
                }
            };

            return container;
        }

        internal static string GetDefaultMediaInfoJsonRootFolder() {
            try {
                var programDataPath = Plugin.Instance?.AppHost?.Resolve<IApplicationPaths>()?.ProgramDataPath;
                if (!string.IsNullOrWhiteSpace(programDataPath)) return Path.Combine(programDataPath, "data", Plugin.PluginName);
            }
            catch {
            }

            return Path.Combine("/config", "data", Plugin.PluginName);
        }
    }
}
