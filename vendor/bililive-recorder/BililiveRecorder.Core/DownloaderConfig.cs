using System.Collections.Generic;

namespace BililiveRecorder.Core
{
    public class DownloaderConfig
    {
        public readonly string? Cookie;
        public readonly IEnumerable<string>? DownloadHeaders;
        public readonly string Url;
        public readonly string OutputPath;
        public readonly double? MaxSize;
        public readonly double? MaxDuration;
        public readonly bool UseSystemProxy;
        public readonly string? Proxy;
        public readonly uint TimingWatchdogTimeout;
        public readonly bool AllowMissingHeader;
        public readonly bool SplitOnScriptTag;
        public readonly bool DisableSplitOnH264AnnexB;

        public DownloaderConfig(
            string url,
            string outputPath,
            string? cookie,
            IEnumerable<string>? downloadHeaders,
            double? maxSize = null,
            double? maxDuration = null,
            bool useSystemProxy = false,
            string? proxy = null,
            uint timingWatchdogTimeout = 10000u,
            bool allowMissingHeader = true,
            bool splitOnScriptTag = false,
            bool disableSplitOnH264AnnexB = false)
        {
            this.Url = url;
            this.OutputPath = outputPath;
            this.Cookie = cookie;
            this.DownloadHeaders = downloadHeaders;
            this.MaxSize = maxSize;
            this.MaxDuration = maxDuration;
            this.UseSystemProxy = useSystemProxy;
            this.Proxy = proxy;
            this.TimingWatchdogTimeout = timingWatchdogTimeout;
            this.AllowMissingHeader = allowMissingHeader;
            this.SplitOnScriptTag = splitOnScriptTag;
            this.DisableSplitOnH264AnnexB = disableSplitOnH264AnnexB;
        }
    }
}
