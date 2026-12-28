using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Logging;
using MediaInfoKeeper.Patch;
using MediaInfoKeeper.Store;

namespace MediaInfoKeeper.Services {
    public class MediaInfoService {
        private readonly IFileSystem fileSystem;
        private readonly ILibraryManager libraryManager;
        private readonly ILogger logger;
        private readonly IMediaSourceManager mediaSourceManager;

        /// <summary>创建 MediaInfo 处理辅助类并注入所需服务。</summary>
        public MediaInfoService(
            ILibraryManager libraryManager,
            IMediaSourceManager mediaSourceManager,
            IFileSystem fileSystem) {
            logger = Plugin.SharedLogger;
            this.libraryManager = libraryManager;
            this.mediaSourceManager = mediaSourceManager;
            this.fileSystem = fileSystem;
        }

        /// <summary>判断条目是否已存在可用的 MediaInfo。</summary>
        public bool HasMediaInfo(BaseItem item) {
            if (item is not IHasMediaSources || !item.RunTimeTicks.HasValue) return false;

            return mediaSourceManager.GetMediaStreams(item.InternalId)
                .Any(stream => stream != null &&
                               (stream.Type == MediaStreamType.Audio || stream.Type == MediaStreamType.Video));
        }

        /// <summary>判断条目当前 MediaInfo 中是否存在音频流。</summary>
        public bool HasAudioStream(BaseItem item) {
            return HasStreamType(item, MediaStreamType.Audio);
        }

        /// <summary>获取指定条目的静态媒体源。</summary>
        public List<MediaSourceInfo> GetStaticMediaSources(BaseItem item, bool enableAlternateMediaSources) {
            if (item is not IHasMediaSources) return new List<MediaSourceInfo>();

            var collectionFolders = libraryManager.GetCollectionFolders(item).Cast<BaseItem>().ToArray();
            var libraryOptions = libraryManager.GetLibraryOptions(item);

            return mediaSourceManager.GetStaticMediaSources(
                item,
                enableAlternateMediaSources,
                false,
                false,
                collectionFolders,
                libraryOptions,
                null);
        }

        /// <summary>构建 MediaInfo 提取所需的刷新选项。</summary>
        private MetadataRefreshOptions GetMediaInfoRefreshOptions() {
            var options = new MetadataRefreshOptions(new DirectoryService(logger, fileSystem));
            ApplyMediaInfoOnlyRefreshOptions(options);
            return options;
        }

        private static void ApplyMediaInfoOnlyRefreshOptions(MetadataRefreshOptions options) {
            options.EnableRemoteContentProbe = true;
            options.MetadataRefreshMode = MetadataRefreshMode.ValidationOnly;
            options.ReplaceAllMetadata = false;
            options.ImageRefreshMode = MetadataRefreshMode.ValidationOnly;
            options.ReplaceAllImages = false;
            options.EnableThumbnailImageExtraction = false;
            options.EnableSubtitleDownloading = false;
        }

        public MediaInfoDocument.MediaInfoRestoreResult RestorePersistedMediaInfo(BaseItem item) {
            if (item is not Video && item is not Audio) return MediaInfoDocument.MediaInfoRestoreResult.Failed;

            var result = Plugin.MediaSourceInfoStore.ApplyToItem(item);
            if (item is Video)
                Plugin.ChaptersStore.ApplyToItem(item);
            else if (item is Audio) Plugin.EmbeddedInfoStore.ApplyToItem(item);

            return result;
        }

        public MediaInfoDocument.MediaInfoRestoreResult RestorePersistedMediaInfoForExistingSource(BaseItem item,
            string source) {
            var displayName = item?.FileName ?? item?.Path ?? item?.Name;
            if (item is not Video && item is not Audio) {
                logger.Info($"{source} 跳过 条目非音视频: {displayName}");
                return MediaInfoDocument.MediaInfoRestoreResult.Failed;
            }

            using (FfProcessGuard.Allow()) {
                var filePath = item.Path;
                if (string.IsNullOrEmpty(filePath)) {
                    logger.Info($"{source} 跳过 无路径: {displayName}");
                    return MediaInfoDocument.MediaInfoRestoreResult.Failed;
                }

                if (IsMissingLocalFile(filePath, GetMediaInfoRefreshOptions().DirectoryService)) {
                    logger.Info($"{source} 跳过 文件不存在: {displayName}");
                    return MediaInfoDocument.MediaInfoRestoreResult.Failed;
                }

                return RestorePersistedMediaInfo(item);
            }
        }

        /// <summary>
        ///     统一提取出口：入库、快捷菜单、Emby 刷新队列、浏览详情等所有入口都经
        ///     MediaInfoRunner 进入这里。失败在此记录（去重累计），成功在此移除记录；
        ///     取消不记录，异常记录后原样抛出由 runner 处理。
        /// </summary>
        internal async Task<bool> ExtractMediaInfoAsync(
            BaseItem item,
            string source,
            CancellationToken cancellationToken,
            MediaStreamType[] requiredStreamTypes = null) {
            if (!(item is Video) && !(item is Audio)) return false;

            var displayName = item.FileName ?? item.Path ?? item.Name;
            var maxAttempts = Math.Max(1, Plugin.Instance.Options.MediaInfo.ExtractMediaInfoAttemptCount);
            string lastReason = null;

            try {
                for (var attempt = 1; attempt <= maxAttempts; attempt++) {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (HasRequiredMediaInfo(item, requiredStreamTypes)) {
                        logger.Info($"{source} 提取媒体信息队列出队 已存在媒体流: {displayName}");
                        ExtractFailureStore.RecordSuccess(item);
                        return true;
                    }

                    var (result, reason) = await ExtractMediaInfoOnceAsync(
                            item,
                            source,
                            displayName,
                            attempt,
                            maxAttempts,
                            requiredStreamTypes,
                            cancellationToken)
                        .ConfigureAwait(false);

                    if (result == MediaInfoExtractionAttemptResult.Succeeded) {
                        ExtractFailureStore.RecordSuccess(item);
                        return true;
                    }

                    lastReason = reason;
                    if (result == MediaInfoExtractionAttemptResult.NotRetryable) {
                        ExtractFailureStore.RecordFailure(item, source, reason);
                        return false;
                    }
                }
            }
            catch (OperationCanceledException) {
                throw;
            }
            catch (Exception ex) {
                ExtractFailureStore.RecordFailure(item, source, $"提取异常：{ex.Message}");
                throw;
            }

            ExtractFailureStore.RecordFailure(item, source,
                maxAttempts > 1 ? $"{lastReason}（已尝试 {maxAttempts} 次）" : lastReason);
            return false;
        }

        private async Task<(MediaInfoExtractionAttemptResult Result, string Reason)> ExtractMediaInfoOnceAsync(
            BaseItem item,
            string source,
            string displayName,
            int attempt,
            int maxAttempts,
            MediaStreamType[] requiredStreamTypes,
            CancellationToken cancellationToken) {
            if (!(item is Video) && !(item is Audio))
                return (MediaInfoExtractionAttemptResult.NotRetryable, "条目非音视频，无法提取");

            using (FfProcessGuard.AllowExtraction(item.InternalId))
            using (var errorCapture = FfProcessGuard.BeginErrorCapture()) {
                var filePath = item.Path;
                if (string.IsNullOrEmpty(filePath)) {
                    logger.Info($"{source} 提取媒体信息跳过 无路径: {displayName}");
                    return (MediaInfoExtractionAttemptResult.NotRetryable, "条目无文件路径，无法提取");
                }

                var refreshOptions = GetMediaInfoRefreshOptions();
                var directoryService = refreshOptions.DirectoryService;

                if (IsMissingLocalFile(filePath, directoryService)) {
                    logger.Info($"{source} 提取媒体信息跳过 文件不存在: {displayName}");
                    return (MediaInfoExtractionAttemptResult.NotRetryable, "媒体文件不存在");
                }

                var deserializeResult = RestorePersistedMediaInfo(item);

                if (deserializeResult == MediaInfoDocument.MediaInfoRestoreResult.Restored ||
                    deserializeResult == MediaInfoDocument.MediaInfoRestoreResult.AlreadyExists) {
                    if (HasRequiredMediaInfo(item, requiredStreamTypes)) {
                        logger.Info($"{source} 提取媒体信息队列出队 已存在媒体流: {displayName}");
                        return (MediaInfoExtractionAttemptResult.Succeeded, null);
                    }

                    logger.Info($"{source} 提取媒体信息恢复后仍无所需媒体流，继续提取: {displayName}");
                }

                var startAttemptSuffix =
                    maxAttempts > 1 && attempt > 1 ? $" 第 {attempt}/{maxAttempts} 次" : string.Empty;
                logger.Info($"{source} 提取开始{startAttemptSuffix}: {displayName}");

                var options = new CustomMetadataProviderOptions {
                    MetadataRefreshOptions = refreshOptions,
                    CollectionFolders = libraryManager.GetCollectionFolders(item).Cast<BaseItem>().ToArray(),
                    LibraryOptions = libraryManager.GetLibraryOptions(item)
                };
                var provider = Plugin.ProviderManager.GetEnabledMetadataProviders(item, options.LibraryOptions)
                    .FirstOrDefault(p => p.GetType().FullName == "Emby.Providers.MediaInfo.FFProbeProvider");
                if (provider == null) {
                    logger.Warn($"{source} 未找到已启用的 FFProbeProvider: {displayName}");
                    return (MediaInfoExtractionAttemptResult.NotRetryable, "未找到已启用的 FFProbeProvider");
                }

                if (!await FFProbeProviderService.ExtractAsync(provider, item, options, cancellationToken)
                        .ConfigureAwait(false))
                    return (MediaInfoExtractionAttemptResult.RetryableFailure, !string.IsNullOrWhiteSpace(errorCapture.LastError) ? $"ffprobe 提取失败：{errorCapture.LastError}" : "FFProbeProvider 提取失败");

                if (!HasRequiredMediaInfo(item, requiredStreamTypes)) {
                    var reason = !string.IsNullOrWhiteSpace(errorCapture.LastError)
                        ? $"ffprobe 提取失败：{errorCapture.LastError}"
                        : "提取后仍无音视频流（源文件可能损坏，或 ffprobe 未返回有效媒体信息）";
                    return (MediaInfoExtractionAttemptResult.RetryableFailure, reason);
                }

                try {
                    Plugin.MediaSourceInfoStore.OverWriteToFile(item);
                    if (item is Audio) Plugin.EmbeddedInfoStore.OverWriteToFile(item);
                }
                catch (Exception ex) {
                    logger.Error($"{source} 媒体信息已保存，但同步 JSON 失败: {displayName} {ex.Message}");
                    logger.Debug(ex.StackTrace);
                }

                logger.Info($"{source} 提取成功: {displayName}");
                return (MediaInfoExtractionAttemptResult.Succeeded, null);
            }
        }

        private bool HasRequiredMediaInfo(BaseItem item, MediaStreamType[] requiredStreamTypes) {
            if (requiredStreamTypes == null || requiredStreamTypes.Length == 0) return HasMediaInfo(item);

            foreach (var streamType in requiredStreamTypes.Distinct())
                if (!HasStreamType(item, streamType))
                    return false;

            return true;
        }

        private bool HasStreamType(BaseItem item, MediaStreamType streamType) {
            if (item is not IHasMediaSources || !item.RunTimeTicks.HasValue) return false;

            return mediaSourceManager.GetMediaStreams(item.InternalId)
                .Any(stream => stream?.Type == streamType);
        }

        private static bool IsMissingLocalFile(string filePath, IDirectoryService directoryService) {
            if (Uri.TryCreate(filePath, UriKind.Absolute, out var uri) && uri.IsAbsoluteUri &&
                uri.Scheme == Uri.UriSchemeFile) {
                var file = directoryService.GetFile(filePath);
                return file?.Exists != true;
            }

            return false;
        }

        private enum MediaInfoExtractionAttemptResult {
            Succeeded,
            RetryableFailure,
            NotRetryable
        }
    }
}
