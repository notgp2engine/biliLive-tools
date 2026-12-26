using System;
using Microsoft.Extensions.DependencyInjection;

namespace BililiveRecorder.Core
{
    internal class DownloaderFactory : IDownloaderFactory
    {
        private readonly IServiceProvider serviceProvider;

        public DownloaderFactory(IServiceProvider serviceProvider)
        {
            this.serviceProvider = serviceProvider;
        }

        public IDownloader CreateDownloader(DownloaderConfig downloaderConfig)
        {
            var scope = this.serviceProvider.CreateScope();
            return ActivatorUtilities.CreateInstance<Downloader>(scope.ServiceProvider, scope, downloaderConfig);
        }
    }
}
