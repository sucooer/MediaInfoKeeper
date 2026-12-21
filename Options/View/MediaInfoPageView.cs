using System;
using System.Threading.Tasks;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Plugins.UI.Views;
using MediaInfoKeeper.Options.Store;
using MediaInfoKeeper.Options.UIBaseClasses.Views;
using MediaInfoKeeper.Store;

namespace MediaInfoKeeper.Options.View {
    internal class MediaInfoPageView : PluginPageView {
        private const string ClearExtractFailuresCommandId = "mediaInfo.clearExtractFailures";
        private readonly MediaInfoOptionsStore store;

        public MediaInfoPageView(PluginInfo pluginInfo, MediaInfoOptionsStore store)
            : base(pluginInfo.Id) {
            this.store = store;
            ContentData = store.GetOptions();
        }

        public MediaInfoOptions Options => ContentData as MediaInfoOptions;

        public override async Task<IPluginUIView> RunCommand(string itemId, string commandId, string data) {
            if (string.Equals(commandId, ClearExtractFailuresCommandId, StringComparison.Ordinal)) {
                var cleared = ExtractFailureStore.Clear();
                if (Plugin.NotificationApi != null)
                    await Plugin.NotificationApi
                        .DisplayMessage(User, cleared > 0 ? $"已清空 {cleared} 条提取失败记录" : "暂无提取失败记录")
                        .ConfigureAwait(false);

                ContentData = store.GetOptions();
                return this;
            }

            return await base.RunCommand(itemId, commandId, data).ConfigureAwait(false);
        }

        public override Task<IPluginUIView> OnSaveCommand(string itemId, string commandId, string data) {
            store.SetOptions(Options);
            ContentData = store.GetOptions();
            return base.OnSaveCommand(itemId, commandId, data);
        }
    }
}
