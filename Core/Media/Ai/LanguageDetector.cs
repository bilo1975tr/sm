using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace StreamMesh.Core.Media.Ai
{
    public readonly struct LanguageDetectionResult
    {
        public string IsoCode { get; }
        public int Confidence { get; }
        public string Reason { get; }

        public LanguageDetectionResult(string isoCode, int confidence, string reason)
        {
            IsoCode = string.IsNullOrWhiteSpace(isoCode) ? "und" : isoCode;
            Confidence = confidence;
            Reason = reason ?? "";
        }
    }

    public static class OfflineLanguageDetector
    {
        public static readonly Dictionary<string, string> IsoToDisplayName = new(StringComparer.OrdinalIgnoreCase)
        {
            { "tr", "Türkçe" }, { "en", "English" }, { "de", "Deutsch" }, { "fr", "Français" }, { "es", "Español" },
            { "ru", "Русский" }, { "it", "Italiano" }, { "ar", "العربية" }, { "ku", "Kurdî" }, { "az", "Azərbaycan" },
            { "tk", "Türkmençe" }, { "nl", "Nederlands" }, { "pt", "Português" }, { "zh", "中文" }, { "ja", "日本語" },
            { "ko", "한국어" }, { "pl", "Polski" }, { "uk", "Українська" }, { "el", "Ελληνικά" }, { "sv", "Svenska" },
            { "ro", "Română" }, { "hu", "Magyar" }, { "cs", "Čeština" }, { "bg", "Български" }, { "sr", "Srpski" },
            { "hr", "Hrvatski" }, { "bs", "Bosanski" }, { "sq", "Shqip" }, { "fa", "فارسی" }, { "da", "Dansk" },
            { "no", "Norsk" }, { "fi", "Suomi" }, { "he", "עברית" }, { "hi", "हिन्दी" }, { "ur", "اردو" },
            { "kk", "Қазақша" }, { "uz", "Oʻzbek" }, { "ka", "ქართული" }, { "hy", "Հայերեն" }, { "mk", "Македонски" },
            { "sk", "Slovenčina" }, { "sl", "Slovenščina" }, { "lt", "Lietuvių" }, { "lv", "Latviešu" }, { "et", "Eesti" },
            { "th", "ไทย" }, { "vi", "Tiếng Việt" }, { "id", "Bahasa Indonesia" }, { "ms", "Bahasa Melayu" },
            { "und", "Bilinmiyor" }
        };

        private static readonly Dictionary<string, string> TagAliasToIso = new(StringComparer.OrdinalIgnoreCase)
        {
            ["tr"] = "tr", ["tur"] = "tr", ["trk"] = "tr", ["turkey"] = "tr", ["turkiye"] = "tr", ["türkiye"] = "tr", ["turkish"] = "tr", ["türkçe"] = "tr", ["turkce"] = "tr", ["türk"] = "tr", ["turk"] = "tr",
            ["de"] = "de", ["deu"] = "de", ["ger"] = "de", ["german"] = "de", ["germany"] = "de", ["deutsch"] = "de", ["deutschland"] = "de", ["almanca"] = "de", ["almanya"] = "de", ["at"] = "de", ["aut"] = "de", ["austria"] = "de", ["ch"] = "de", ["che"] = "de", ["switzerland"] = "de",
            ["en"] = "en", ["eng"] = "en", ["english"] = "en", ["ingilizce"] = "en", ["uk"] = "en", ["gb"] = "en", ["us"] = "en", ["usa"] = "en", ["ca"] = "en", ["can"] = "en", ["canada"] = "en", ["au"] = "en", ["aus"] = "en", ["australia"] = "en", ["ie"] = "en", ["nz"] = "en", ["england"] = "en", ["britain"] = "en",
            ["fr"] = "fr", ["fra"] = "fr", ["fre"] = "fr", ["french"] = "fr", ["france"] = "fr", ["français"] = "fr", ["francais"] = "fr", ["fransızca"] = "fr", ["fransizca"] = "fr", ["fransa"] = "fr",
            ["es"] = "es", ["spa"] = "es", ["esp"] = "es", ["spanish"] = "es", ["spain"] = "es", ["españa"] = "es", ["espana"] = "es", ["ispanyolca"] = "es", ["mx"] = "es", ["ar_es"] = "es", ["latino"] = "es",
            ["it"] = "it", ["ita"] = "it", ["italian"] = "it", ["italy"] = "it", ["italia"] = "it", ["italiano"] = "it", ["italyanca"] = "it", ["italya"] = "it",
            ["ru"] = "ru", ["rus"] = "ru", ["russian"] = "ru", ["russia"] = "ru", ["rusça"] = "ru", ["rusca"] = "ru", ["rusya"] = "ru",
            ["ar"] = "ar", ["ara"] = "ar", ["arb"] = "ar", ["arabic"] = "ar", ["arabia"] = "ar", ["arapça"] = "ar", ["arapca"] = "ar", ["ae"] = "ar", ["sa"] = "ar", ["eg"] = "ar", ["qa"] = "ar", ["lb"] = "ar", ["ma"] = "ar", ["iq"] = "ar",
            ["az"] = "az", ["aze"] = "az", ["azerbaijan"] = "az", ["azerbaycan"] = "az", ["azeri"] = "az",
            ["tk"] = "tk", ["tuk"] = "tk", ["tkm"] = "tk", ["turkmen"] = "tk", ["türkmen"] = "tk", ["turkmenistan"] = "tk", ["türkmenistan"] = "tk",
            ["ku"] = "ku", ["kur"] = "ku", ["kurdish"] = "ku", ["kurdi"] = "ku", ["kurdî"] = "ku", ["kürtçe"] = "ku", ["kurtce"] = "ku",
            ["nl"] = "nl", ["nld"] = "nl", ["dut"] = "nl", ["dutch"] = "nl", ["netherlands"] = "nl", ["nederland"] = "nl", ["holland"] = "nl", ["hollanda"] = "nl", ["be"] = "nl",
            ["pt"] = "pt", ["por"] = "pt", ["portuguese"] = "pt", ["portugal"] = "pt", ["brazil"] = "pt", ["brasil"] = "pt", ["br"] = "pt", ["portekizce"] = "pt",
            ["pl"] = "pl", ["pol"] = "pl", ["polish"] = "pl", ["poland"] = "pl", ["polska"] = "pl", ["polonya"] = "pl",
            ["ro"] = "ro", ["ron"] = "ro", ["rum"] = "ro", ["romanian"] = "ro", ["romania"] = "ro", ["romanya"] = "ro",
            ["bg"] = "bg", ["bul"] = "bg", ["bulgarian"] = "bg", ["bulgaria"] = "bg", ["bulgaristan"] = "bg",
            ["sq"] = "sq", ["alb"] = "sq", ["sqi"] = "sq", ["albania"] = "sq", ["albanian"] = "sq", ["arnavutça"] = "sq", ["al"] = "sq",
            ["el"] = "el", ["gre"] = "el", ["ell"] = "el", ["gr"] = "el", ["greek"] = "el", ["greece"] = "el", ["yunanca"] = "el", ["yunanistan"] = "el",
            ["fa"] = "fa", ["per"] = "fa", ["fas"] = "fa", ["persian"] = "fa", ["farsi"] = "fa", ["iran"] = "fa", ["ir"] = "fa", ["farsça"] = "fa",
            ["uk"] = "uk", ["ukr"] = "uk", ["ua"] = "uk", ["ukrainian"] = "uk", ["ukraine"] = "uk", ["ukrayna"] = "uk",
            ["sv"] = "sv", ["swe"] = "sv", ["se"] = "sv", ["swedish"] = "sv", ["sweden"] = "sv",
            ["hu"] = "hu", ["hun"] = "hu", ["hungarian"] = "hu", ["hungary"] = "hu",
            ["cs"] = "cs", ["cze"] = "cs", ["ces"] = "cs", ["cz"] = "cs", ["czech"] = "cs",
            ["sr"] = "sr", ["srp"] = "sr", ["rs"] = "sr", ["serbian"] = "sr", ["serbia"] = "sr",
            ["hr"] = "hr", ["hrv"] = "hr", ["croatian"] = "hr", ["croatia"] = "hr",
            ["bs"] = "bs", ["bos"] = "bs", ["ba"] = "bs", ["bosnian"] = "bs", ["bosnia"] = "bs",
            ["da"] = "da", ["dan"] = "da", ["dk"] = "da", ["danish"] = "da", ["denmark"] = "da",
            ["no"] = "no", ["nor"] = "no", ["norwegian"] = "no", ["norway"] = "no",
            ["fi"] = "fi", ["fin"] = "fi", ["finnish"] = "fi", ["finland"] = "fi",
            ["ja"] = "ja", ["jpn"] = "ja", ["jp"] = "ja", ["japanese"] = "ja", ["japan"] = "ja",
            ["ko"] = "ko", ["kor"] = "ko", ["kr"] = "ko", ["korean"] = "ko", ["korea"] = "ko",
            ["zh"] = "zh", ["chi"] = "zh", ["zho"] = "zh", ["cn"] = "zh", ["tw"] = "zh", ["chinese"] = "zh", ["china"] = "zh",
            ["hi"] = "hi", ["hin"] = "hi", ["hindi"] = "hi", ["india"] = "hi",
            ["he"] = "he", ["heb"] = "he", ["il"] = "he", ["hebrew"] = "he", ["israel"] = "he"
        };

        private static readonly Regex BracketTagRegex = new(
            @"(?:[\[|\(┃\|]\s*([a-zA-Z]{2,3})\s*[\]|\)┃\|])",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex LeadingPrefixRegex = new(
            @"^(?:(?:\d+\.|\*|✨|┃|▶)?\s*)?([a-zA-Z]{2,3})\s*[\•\:\-\|\/]",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex EpgCountrySuffixRegex = new(
            @"\.(tr|de|at|ch|en|uk|gb|us|ca|au|fr|es|it|ru|ar|az|tk|ku|nl|pt|br|pl|ro|bg|al|gr|ir|ua|se|hu|cz|rs|hr|ba|dk|no|fi|jp|kr|cn|il|in)(?:@\w+)?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly (string Lang, string[] StrongTokens)[] DomainKeywordRules =
        {
            ("tk", new[] { "turkmenistan", "türkmenistan", "turkmen", "türkmen", "altyn asyr", "yaslyk", "yaşlyk", "ashgabat", "aşgabat", "türkmen owazy", "watan" }),
            ("az", new[] { "azerbaijan", "azerbaycan", "azeri", "aztv", "ictimai", "xezer tv", "xəzər", "idman tv", "cbc sport", "arb tv", "azad azerbaijan" }),
            ("ku", new[] { "kurdish", "kürtçe", "kurdistan", "rudaw", "kurdistan 24", "k24", "trt kurdi", "zarok tv" }),
            ("tr", new[] {
                "turkey", "türkiye", "turkiye", "turkish", "türkçe", "turkce", "yerli dizi", "yabancı dizi", "yerli film", "yeşilçam", "yesilcam",
                "trt ", "trt1", "trt 1", "trt haber", "trt spor", "trt çocuk", "trt cocuk", "trt belgesel", "trt müzik", "trt turk",
                "show tv", "kanal d", "kanal 7", "star tv", "fox turk", "now tv tr", "tv8", "atv", "a haber", "a spor", "cnntürk", "cnn türk",
                "habertürk", "haberturk", "halk tv", "tele1", "szc tv", "tgrt", "beyaz tv", "teve2", "ülke tv", "ulke tv", "24 tv", "360 tv",
                "bein sports", "s sport", "tivibu", "tabii", "exxen", "blutv", "sinema tv", "sinema aile", "sinema aksiyon", "cnseninle",
                "lezzet yolculuğu", "bölüm", "sezon", "ulusal", "radyo"
            }),
            ("de", new[] {
                "germany", "deutschland", "deutsch", "german", "almanca", "almanya", "austria", "österreich", "osterreich", "switzerland", "schweiz",
                "das erste", "zdf", "rtl ", "rtl2", "rtl ii", "sat.1", "sat 1", "prosieben", "pro7", "kabel eins", "kabel 1", "vox", "3sat",
                "ndr ", "wdr ", "swr ", "mdr ", "rbb ", "br fernsehen", "hr fernsehen", "kika", "phoenix", "n-tv", "welt", "sport1",
                "dazn de", "sky bundesliga", "orf ", "srf ", "servustv", "servus tv", "puls 4", "super rtl", "sixx", "dmax de", "tagesschau",
                "staffel", "folge"
            }),
            ("en", new[] {
                "english", "ingilizce", "united states", "united kingdom", "great britain", "england", "britain", "canada", "australia", "ireland", "new zealand",
                "bbc ", "bbc one", "bbc two", "bbc news", "itv", "channel 4", "channel 5", "sky news", "sky sports", "cnn", "msnbc", "cnbc",
                "fox news", "cbs ", "nbc ", "abc news", "espn", "nfl ", "nba ", "mlb ", "hbo", "syfy", "usa network", "pluto tv", "samsung tv",
                "traffic cam", "traffic camera", "traffic cams", "highway cam", "dot cam", "earthcam",
                "georgia - traffic", "california - traffic", "new york - traffic", "virginia - traffic", "kansas - traffic",
                "mississippi - traffic", "colorado - traffic", "florida - traffic", "texas - traffic", "ohio - traffic",
                "pennsylvania - traffic", "illinois - traffic", "michigan - traffic", "washington - traffic", "nevada - traffic",
                "arizona - traffic", "utah - traffic", "oregon - traffic", "indiana - traffic", "wisconsin - traffic",
                "minnesota - traffic", "iowa - traffic", "missouri - traffic", "alabama - traffic", "louisiana - traffic",
                "kentucky - traffic", "tennessee - traffic", "maryland - traffic", "delaware - traffic", "new jersey - traffic",
                "connecticut - traffic", "massachusetts - traffic", "north carolina", "south carolina", "west virginia"
            }),
            ("fr", new[] { "france", "français", "francais", "french", "fransızca", "tf1", "france 2", "france 3", "france 4", "france 5", "france 24", "bfmtv", "bfm tv", "m6 ", "canal+", "cnews", "gulli", "rmc" }),
            ("es", new[] { "spain", "españa", "espana", "spanish", "ispanyolca", "mexico", "argentina", "colombia", "chile", "peru", "tve ", "la 1", "la 2", "antena 3", "telecinco", "lasexta", "la sexta", "cuatro", "movistar", "telemundo", "univision", "espn deportes", "fox deportes" }),
            ("it", new[] { "italy", "italia", "italian", "italyanca", "rai 1", "rai 2", "rai 3", "rai news", "canale 5", "italia 1", "rete 4", "la7", "sky tg24", "mediaset" }),
            ("ru", new[] { "russia", "russian", "rusça", "rusya", "первый канал", "россия 1", "россия 24", "нтв", "тнт", "стс", "рен тв", "матч тв", "russia today" }),
            ("ar", new[] { "arabic", "arabia", "arapça", "al jazeera", "aljazeera", "al arabiya", "mbc ", "rotana", "dubai tv", "abu dhabi", "cairo", "nile ", "elsharq", "spacetoon" }),
            ("nl", new[] { "netherlands", "nederland", "dutch", "hollanda", "npo 1", "npo 2", "npo 3", "rtl 4", "rtl 5", "sbs6", "veronica", "ziggo" }),
            ("pt", new[] { "portugal", "portuguese", "portekizce", "brazil", "brasil", "globo", "sbt ", "band ", "record tv", "rtp 1", "rtp 2", "sic ", "tvi " }),
            ("pl", new[] { "poland", "polska", "polish", "polonya", "tvp 1", "tvp 2", "tvp info", "polsat", "tvn " }),
            ("ro", new[] { "romania", "romanian", "romanya", "pro tv", "antena 1", "tvr 1", "digi 24", "kanald ro" }),
            ("bg", new[] { "bulgaria", "bulgarian", "bulgaristan", "bnt 1", "btv ", "nova tv bg" }),
            ("sq", new[] { "albania", "albanian", "arnavutça", "klan ", "top channel", "rtsh", "tring" }),
            ("el", new[] { "greece", "greek", "yunanca", "yunanistan", "ert1", "ert 1", "mega tv", "skai ", "ant1 gr", "alpha tv" }),
            ("fa", new[] { "persian", "farsi", "farsça", "iran", "irib", "manoto", "gem tv", "bbc persian" })
        };

        private static readonly HashSet<string> TurkishStopWords = new(StringComparer.OrdinalIgnoreCase)
        {
            "ve", "ile", "bir", "bu", "da", "de", "icin", "için", "nasil", "nasıl", "nedir", "gibi", "daha", "cok", "çok",
            "yeni", "bolum", "bölüm", "sezon", "yerli", "yabanci", "yabancı", "turkce", "türkçe", "dublaj", "altyazi", "altyazılı",
            "ailece", "temizligi", "temizliği", "yolculugu", "yolculuğu", "macera", "maceralari", "maceraları", "oyun", "sarki", "şarkı",
            "cocugu", "çocuk", "çizgi", "haber", "spor", "sinema", "belgesel", "muzik", "müzik", "radyo", "canli", "canlı"
        };

        private static readonly HashSet<string> GermanStopWords = new(StringComparer.OrdinalIgnoreCase)
        {
            "der", "die", "das", "und", "mit", "von", "für", "fur", "aus", "bei", "nach", "über", "uber", "unter",
            "folge", "staffel", "teil", "nachrichten", "krimi", "komödie", "dokuserie", "fernsehen", "kinder", "heimat", "welt"
        };

        private static readonly HashSet<string> EnglishStopWords = new(StringComparer.OrdinalIgnoreCase)
        {
            "the", "and", "with", "from", "for", "live", "news", "sports", "movie", "movies", "classic", "rock",
            "kids", "music", "channel", "network", "world", "show", "episode", "season", "traffic", "camera", "cameras", "highway"
        };

        public static string NormalizeLanguageInput(string? rawLang)
        {
            if (string.IsNullOrWhiteSpace(rawLang)) return "und";
            string trimmed = rawLang.Trim();

            var lower = trimmed.ToLowerInvariant();
            if (TagAliasToIso.TryGetValue(lower, out var direct))
            {
                return direct;
            }

            // Explicit tagged country/language inside attribute or name
            var tagRes = DetectFromTagsOnly(trimmed);
            if (tagRes != "und") return tagRes;

            // Split compound values e.g. "tr, en" or "Turkish / English"
            var parts = trimmed.Split(new[] { ',', ';', '/', '|', '[', ']', '(', ')' }, StringSplitOptions.RemoveEmptyEntries);
            var normalizedParts = new List<string>();
            foreach (var part in parts)
            {
                string p = part.Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(p)) continue;
                int sepIdx = p.IndexOfAny(new[] { '-', '_' });
                string baseP = sepIdx > 0 ? p.Substring(0, sepIdx) : p;

                if (TagAliasToIso.TryGetValue(p, out var mapped))
                {
                    if (!normalizedParts.Contains(mapped)) normalizedParts.Add(mapped);
                }
                else if (TagAliasToIso.TryGetValue(baseP, out var baseMapped))
                {
                    if (!normalizedParts.Contains(baseMapped)) normalizedParts.Add(baseMapped);
                }
                else if (IsoToDisplayName.ContainsKey(baseP) && baseP != "und")
                {
                    if (!normalizedParts.Contains(baseP)) normalizedParts.Add(baseP);
                }
            }

            return normalizedParts.Count > 0 ? string.Join(",", normalizedParts) : "und";
        }

        public static string DetectFromTagsOnly(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return "und";
            string t = text.Trim();

            var mBracket = BracketTagRegex.Match(t);
            if (mBracket.Success)
            {
                string tok = mBracket.Groups[1].Value.Trim();
                if (TagAliasToIso.TryGetValue(tok, out var iso)) return iso;
            }

            var mPrefix = LeadingPrefixRegex.Match(t);
            if (mPrefix.Success)
            {
                string tok = mPrefix.Groups[1].Value.Trim();
                if (TagAliasToIso.TryGetValue(tok, out var iso)) return iso;
            }

            // Tail country tag like "Syfy DE", "TRT 1 TR"
            var mTail = Regex.Match(t, @"\s+(TR|DE|EN|UK|US|FR|ES|IT|RU|AR|AZ|NL|PT|PL|RO|BG|TK|KU|GR|AL)$", RegexOptions.IgnoreCase);
            if (mTail.Success && TagAliasToIso.TryGetValue(mTail.Groups[1].Value, out var tailIso))
            {
                return tailIso;
            }

            return "und";
        }

        public static LanguageDetectionResult Detect(string? name, string? groupTitle = null, string? url = null, string? playlistUrl = null, string? epgId = null, string? currentLang = null)
        {
            // 1. EpgId country suffix (very reliable: e.g. TRTHaber.tr, ZDF.de, BBC.uk)
            if (!string.IsNullOrWhiteSpace(epgId))
            {
                var epgMatch = EpgCountrySuffixRegex.Match(epgId.Trim());
                if (epgMatch.Success)
                {
                    string suffix = epgMatch.Groups[1].Value.ToLowerInvariant();
                    if (TagAliasToIso.TryGetValue(suffix, out var isoFromEpg))
                    {
                        return new LanguageDetectionResult(isoFromEpg, 95, $"EPG Kimliği (.{suffix})");
                    }
                }
            }

            // 2. Explicit tag in GroupTitle or Name ([TR], DE:, |EN|, etc.)
            string groupTag = DetectFromTagsOnly(groupTitle);
            if (groupTag != "und") return new LanguageDetectionResult(groupTag, 94, "Grup Dil Etiketi");

            string nameTag = DetectFromTagsOnly(name);
            if (nameTag != "und") return new LanguageDetectionResult(nameTag, 93, "Kanal Adı Dil Etiketi");

            // 3. Domain / Country / Network / State keywords across GroupTitle + Name
            string combined = $"{groupTitle} {name}".Trim();
            string combinedLower = combined.ToLowerInvariant();

            // Check specific country/network rules (tk and az BEFORE tr so Turkmenistan isn't swallowed by "turk"!)
            foreach (var (lang, tokens) in DomainKeywordRules)
            {
                foreach (var tok in tokens)
                {
                    if (combinedLower.Contains(tok))
                    {
                        return new LanguageDetectionResult(lang, 90, $"Anahtar Kelime ({tok.Trim()})");
                    }
                }
            }

            // 4. Preserve already valid normalized non-und language if not contradicted
            if (!string.IsNullOrWhiteSpace(currentLang) && !string.Equals(currentLang, "und", StringComparison.OrdinalIgnoreCase))
            {
                string normExisting = NormalizeLanguageInput(currentLang);
                if (normExisting != "und")
                {
                    return new LanguageDetectionResult(normExisting, 88, "Mevcut M3U/Kaynak Dili");
                }
            }

            // 5. Unicode script analysis (Cyrillic, Arabic, Greek, CJK, Hangul, Kana, Turkish exclusive letters, German ß/ä)
            int cyrillic = 0, arabic = 0, greek = 0, hangul = 0, cjk = 0, kana = 0, hebrew = 0;
            int trUnique = 0, deUnique = 0;

            foreach (char ch in combined)
            {
                if (ch >= '\u0400' && ch <= '\u04FF') cyrillic++;
                else if (ch >= '\u0600' && ch <= '\u06FF') arabic++;
                else if (ch >= '\u0370' && ch <= '\u03FF') greek++;
                else if (ch >= '\uAC00' && ch <= '\uD7AF') hangul++;
                else if ((ch >= '\u3040' && ch <= '\u30FF')) kana++;
                else if (ch >= '\u4E00' && ch <= '\u9FFF') cjk++;
                else if (ch >= '\u0590' && ch <= '\u05FF') hebrew++;
                else if (ch is 'ğ' or 'Ğ' or 'ş' or 'Ş' or 'ı' or 'İ') trUnique++;
                else if (ch is 'ß' or 'ä' or 'Ä') deUnique++;
            }

            if (cyrillic >= 2) return new LanguageDetectionResult("ru", 88, "Kiril Alfabesi");
            if (arabic >= 2) return new LanguageDetectionResult("ar", 88, "Arap Alfabesi");
            if (greek >= 2) return new LanguageDetectionResult("el", 88, "Yunan Alfabesi");
            if (hangul >= 2) return new LanguageDetectionResult("ko", 90, "Kore Alfabesi");
            if (kana >= 2) return new LanguageDetectionResult("ja", 90, "Japon Alfabesi");
            if (cjk >= 2) return new LanguageDetectionResult("zh", 86, "Çin Karakterleri");
            if (hebrew >= 2) return new LanguageDetectionResult("he", 88, "İbranice Alfabe");

            // 6. Token/Stop-word & diacritic scoring (Turkish vs German vs English)
            var words = Regex.Split(combinedLower, @"[^\p{L}0-9]+").Where(w => w.Length >= 2).ToList();
            int trScore = trUnique * 4;
            int deScore = deUnique * 4;
            int enScore = 0;

            foreach (var w in words)
            {
                if (TurkishStopWords.Contains(w)) trScore += 3;
                if (GermanStopWords.Contains(w)) deScore += 3;
                if (EnglishStopWords.Contains(w)) enScore += 2;
            }

            // Turkish umlauts (ö/ü/ç) reinforce Turkish if no German signal exists
            if (combinedLower.IndexOfAny(new[] { 'ç', 'ö', 'ü' }) >= 0)
            {
                if (deScore == 0) trScore += 2;
                else deScore += 1;
            }

            if (trScore >= 3 && trScore > deScore && trScore >= enScore)
                return new LanguageDetectionResult("tr", Math.Min(92, 74 + trScore * 3), "Türkçe Dil Analizi");
            if (deScore >= 3 && deScore > trScore && deScore >= enScore)
                return new LanguageDetectionResult("de", Math.Min(92, 74 + deScore * 3), "Almanca Dil Analizi");
            if (enScore >= 4 && enScore > trScore && enScore > deScore)
                return new LanguageDetectionResult("en", Math.Min(86, 70 + enScore * 2), "İngilizce Dil Analizi");

            // 7. SourceProfileResolver + Playlist URL path / filename hint (e.g. .../tr.m3u, .../turkey.m3u, .../de.m3u)
            if (!string.IsNullOrWhiteSpace(playlistUrl))
            {
                var srcProfile = SourceProfileResolver.Resolve(playlistUrl);
                if (srcProfile != null && !string.IsNullOrWhiteSpace(srcProfile.DefaultLanguage))
                {
                    return new LanguageDetectionResult(srcProfile.DefaultLanguage!, 86, $"Kaynak Profili ({srcProfile.ProfileName})");
                }

                string plLower = playlistUrl.ToLowerInvariant();
                if (Regex.IsMatch(plLower, @"(?:^|[\/_\-\.])(tr|tur|turkey|turkiye)(?:\.|\/|$)"))
                    return new LanguageDetectionResult("tr", 82, "Liste Kaynak Adı");
                if (Regex.IsMatch(plLower, @"(?:^|[\/_\-\.])(de|deu|germany|deutsch)(?:\.|\/|$)"))
                    return new LanguageDetectionResult("de", 82, "Liste Kaynak Adı");
                if (Regex.IsMatch(plLower, @"(?:^|[\/_\-\.])(en|eng|usa|uk|us|gb)(?:\.|\/|$)"))
                    return new LanguageDetectionResult("en", 82, "Liste Kaynak Adı");
                if (Regex.IsMatch(plLower, @"(?:^|[\/_\-\.])(fr|fra|france)(?:\.|\/|$)"))
                    return new LanguageDetectionResult("fr", 82, "Liste Kaynak Adı");
                if (Regex.IsMatch(plLower, @"(?:^|[\/_\-\.])(es|esp|spain)(?:\.|\/|$)"))
                    return new LanguageDetectionResult("es", 82, "Liste Kaynak Adı");
                if (Regex.IsMatch(plLower, @"(?:^|[\/_\-\.])(it|ita|italy)(?:\.|\/|$)"))
                    return new LanguageDetectionResult("it", 82, "Liste Kaynak Adı");
                if (Regex.IsMatch(plLower, @"(?:^|[\/_\-\.])(ru|rus|russia)(?:\.|\/|$)"))
                    return new LanguageDetectionResult("ru", 82, "Liste Kaynak Adı");
                if (Regex.IsMatch(plLower, @"(?:^|[\/_\-\.])(ar|ara|arabia)(?:\.|\/|$)"))
                    return new LanguageDetectionResult("ar", 82, "Liste Kaynak Adı");
            }

            return new LanguageDetectionResult("und", 30, "Tespit Edilemedi");
        }

        public static string GetDisplayName(string? isoCode)
        {
            if (string.IsNullOrWhiteSpace(isoCode)) return "Bilinmiyor";
            var parts = isoCode.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
            var names = new List<string>();
            foreach (var part in parts)
            {
                string p = part.Trim().ToLowerInvariant();
                if (IsoToDisplayName.TryGetValue(p, out var name)) names.Add(name);
                else names.Add(p.ToUpperInvariant());
            }
            return names.Count > 0 ? string.Join(", ", names) : "Bilinmiyor";
        }
    }
}
