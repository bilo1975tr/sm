using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using StreamMesh.Models;
using StreamMesh.Core.Database;

namespace StreamMesh.Core.Media
{
    public class SmartNormalizationEngine
    {
        private static readonly SmartNormalizationEngine _instance = new SmartNormalizationEngine();
        public static SmartNormalizationEngine Instance => _instance;

        private SmartNormalizationEngine() { }

        public void NormalizeChannel(Channel channel)
        {
            if (channel == null) return;

            Ai.M3uImportOptions? opts = null;
            if (channel.Notes == "FORCE_CAT")
            {
                channel.Notes = "";
                opts = new Ai.M3uImportOptions
                {
                    ContentTypeHint = Ai.MediaIntelligenceEngine.NormalizeCategoryLabel(channel.Category),
                    ExcludeUnknownLanguage = false
                };
            }

            Ai.MediaIntelligenceEngine.Instance.ClassifySingle(channel, opts);
            if (string.IsNullOrWhiteSpace(channel.Category)) channel.Category = "TV";
        }
    }
}
