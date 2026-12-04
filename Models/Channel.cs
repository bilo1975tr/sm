using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Linq;
using System.Text.RegularExpressions;

namespace StreamMesh.Models
{
    public class Channel : INotifyPropertyChanged
    {
        private string _name = string.Empty;
        private string _url = string.Empty;
        private string _logoUrl = string.Empty;
        private string _groupTitle = "Genel";
        private string _category = "TV";
        private string _language = "und";
        private string _sourceType = "M3U"; // M3U, YOUTUBE, ACESTREAM
        private string _playlistUrl = string.Empty;
        private string _epgId = string.Empty;
        private string _epgUrl = string.Empty;
        private string _currentEpgTitle = "Yükleniyor...";
        private string _currentEpgTime = "--:--";
        private bool _isFavorite = false;
        private bool _isVerified = false;
        private bool _isLocked = false;
        private bool _isEpgLocked = false;
        private bool _isPremium = false;
        private bool _isWatched = false;
        private string _notes = string.Empty;
        private DateTime _createdAt = DateTime.Now;
        private int _personalWatchCount = 0;
        private int _viewersCount = 0;
        private long _lastPositionMs = 0;
        private string _urlSpeeds = ""; // JSON string for URL-speed mapping
        private int _m3uLineNumber = 0;
        private string _rawM3uBlock = string.Empty;

        private string _validationStatusDisplay = string.Empty;
        public string ValidationStatusDisplay
        {
            get => _validationStatusDisplay;
            set { if (_validationStatusDisplay != value) { _validationStatusDisplay = value; OnPropertyChanged(); } }
        }

        private bool _isSelected = false;
        public bool IsSelected
        {
            get => _isSelected;
            set { if (_isSelected != value) { _isSelected = value; OnPropertyChanged(); } }
        }

        public long LastPositionMs { get => _lastPositionMs; set { _lastPositionMs = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasResumePosition)); } }
        public bool HasResumePosition => _lastPositionMs > 0;

        private int _preferredNameIndex = 0;
        private int _preferredUrlIndex = 0;
        private int _preferredLogoIndex = 0;
        private int _preferredEpgIndex = 0;

        public int PreferredNameIndex { get => _preferredNameIndex; set { _preferredNameIndex = value; OnPropertyChanged(); OnPropertyChanged(nameof(PrimaryName)); } }
        public int PreferredUrlIndex { get => _preferredUrlIndex; set { _preferredUrlIndex = value; OnPropertyChanged(); OnPropertyChanged(nameof(PrimaryUrl)); } }
        public int PreferredLogoIndex { get => _preferredLogoIndex; set { _preferredLogoIndex = value; OnPropertyChanged(); OnPropertyChanged(nameof(LogoUrl)); OnPropertyChanged(nameof(PrimaryLogoUrl)); } }
        public int PreferredEpgIndex { get => _preferredEpgIndex; set { _preferredEpgIndex = value; OnPropertyChanged(); OnPropertyChanged(nameof(EpgId)); } }

        public string UrlSpeeds { get => _urlSpeeds; set { _urlSpeeds = value; OnPropertyChanged(); } }

        public static bool IsPosterMode { get; set; } = true;

        // Metadata Fields
        private string _imdbId = string.Empty;
        private string _overview = string.Empty;
        private string _backdropUrl = string.Empty;
        private string _cast = string.Empty;
        private string _imdbRatingValue = string.Empty;
        private string _releaseYear = string.Empty;

        // HTTP Headers & Metadata (M3U / IPTV)
        private string _httpUserAgent = string.Empty;
        private string _httpReferer = string.Empty;
        private string _httpCookie = string.Empty;
        private string _httpOrigin = string.Empty;
        private Dictionary<string, string> _customHeaders = new(StringComparer.OrdinalIgnoreCase);

        public string HttpUserAgent
        {
            get => _httpUserAgent;
            set { if (_httpUserAgent != value) { _httpUserAgent = value; OnPropertyChanged(); } }
        }

        public string HttpReferer
        {
            get => _httpReferer;
            set { if (_httpReferer != value) { _httpReferer = value; OnPropertyChanged(); } }
        }

        public string HttpCookie
        {
            get => _httpCookie;
            set { if (_httpCookie != value) { _httpCookie = value; OnPropertyChanged(); } }
        }

        public string HttpOrigin
        {
            get => _httpOrigin;
            set { if (_httpOrigin != value) { _httpOrigin = value; OnPropertyChanged(); } }
        }

        public Dictionary<string, string> CustomHeaders
        {
            get => _customHeaders;
            set { if (_customHeaders != value) { _customHeaders = value; OnPropertyChanged(); } }
        }

        public string ImdbId
        {
            get => _imdbId;
            set { if (_imdbId != value) { _imdbId = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasImdb)); } }
        }

        public string Overview
        {
            get => _overview;
            set
            {
                if (_overview != value)
                {
                    _overview = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(HasOverview));
                }
            }
        }

        public string BackdropUrl
        {
            get => _backdropUrl;
            set { if (_backdropUrl != value) { _backdropUrl = value; OnPropertyChanged(); } }
        }

        public string Cast
        {
            get => _cast;
            set
            {
                if (_cast != value)
                {
                    _cast = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(HasCast));
                }
            }
        }

        public string ImdbRatingValue
        {
            get => _imdbRatingValue;
            set
            {
                if (_imdbRatingValue != value)
                {
                    _imdbRatingValue = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(ImdbRating));
                    OnPropertyChanged(nameof(HasImdbRating));
                }
            }
        }

        public string ReleaseYear
        {
            get => _releaseYear;
            set
            {
                if (_releaseYear != value)
                {
                    _releaseYear = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(MovieYear));
                    OnPropertyChanged(nameof(HasMovieYear));
                    OnPropertyChanged(nameof(HeroMetaSummary));
                }
            }
        }

        public string Id { get; set; } = Guid.NewGuid().ToString();

        public bool IsPremium
        {
            get => _isPremium;
            set { if (_isPremium != value) { _isPremium = value; OnPropertyChanged(); } }
        }

        public bool IsVerified
        {
            get => _isVerified;
            set { if (_isVerified != value) { _isVerified = value; OnPropertyChanged(); } }
        }

        public bool IsLocked
        {
            get => _isLocked;
            set { if (_isLocked != value) { _isLocked = value; OnPropertyChanged(); } }
        }

        public bool IsEpgLocked
        {
            get => _isEpgLocked;
            set { if (_isEpgLocked != value) { _isEpgLocked = value; OnPropertyChanged(); } }
        }

        public bool IsWatched
        {
            get => _isWatched;
            set { if (_isWatched != value) { _isWatched = value; OnPropertyChanged(); } }
        }

        public string Notes
        {
            get => _notes;
            set { if (_notes != value) { _notes = value; OnPropertyChanged(); } }
        }

        public DateTime CreatedAt
        {
            get => _createdAt;
            set { if (_createdAt != value) { _createdAt = value; OnPropertyChanged(); } }
        }

        public int PersonalWatchCount
        {
            get => _personalWatchCount;
            set { if (_personalWatchCount != value) { _personalWatchCount = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasPersonalWatch)); } }
        }

        public int ViewersCount
        {
            get => _viewersCount;
            set { if (_viewersCount != value) { _viewersCount = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasViewers)); } }
        }

        public bool HasViewers => _viewersCount > 0;
        public bool HasPersonalWatch => _personalWatchCount > 0;

        public string Name
        {
            get => _name;
            set { if (_name != value) { _name = value; _cachedCleanName = null; OnPropertyChanged(); OnPropertyChanged(nameof(PrimaryName)); OnPropertyChanged(nameof(CleanName)); OnPropertyChanged(nameof(NamesCount)); OnPropertyChanged(nameof(HasMultipleNames)); } }
        }

        public string PrimaryName
        {
            get
            {
                var list = GetNamesList();
                if (list.Count == 0) return Name ?? "";
                if (PreferredNameIndex >= 0 && PreferredNameIndex < list.Count) return list[PreferredNameIndex];
                return list[0];
            }
        }

        public string MonogramText => StreamMesh.Core.Media.ChannelLogoManager.GenerateMonogram(PrimaryName);

        public int NamesCount => GetNamesList().Count;
        public bool HasMultipleNames => NamesCount > 1;

        public string EpgId
        {
            get => _epgId;
            set { if (_epgId != value) { _epgId = value; OnPropertyChanged(); OnPropertyChanged(nameof(EpgsCount)); OnPropertyChanged(nameof(HasMultipleEpgs)); } }
        }

        public int EpgsCount => GetEpgIdList().Count;
        public bool HasMultipleEpgs => EpgsCount > 1;

        public string EpgUrl
        {
            get => _epgUrl;
            set { if (_epgUrl != value) { _epgUrl = value; OnPropertyChanged(); } }
        }

        public bool IsFavorite
        {
            get => _isFavorite;
            set { if (_isFavorite != value) { _isFavorite = value; OnPropertyChanged(); } }
        }

        public string Url
        {
            get => _url;
            set { if (_url != value) { _url = value; OnPropertyChanged(); OnPropertyChanged(nameof(PrimaryUrl)); OnPropertyChanged(nameof(SourcesCount)); OnPropertyChanged(nameof(HasMultipleSources)); OnPropertyChanged(nameof(SourcesBadgeText)); } }
        }

        public string PrimaryUrl
        {
            get
            {
                var list = GetUrlList();
                if (list.Count == 0) return Url ?? "";
                if (PreferredUrlIndex >= 0 && PreferredUrlIndex < list.Count) return list[PreferredUrlIndex];
                return list[0];
            }
        }

        public int SourcesCount => string.IsNullOrEmpty(_url) ? 0 : _url.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Length;
        public bool HasMultipleSources => SourcesCount > 1;
        public string SourcesBadgeText => SourcesCount > 1 ? $"{SourcesCount} kaynak" : "";

        public string LogoUrl
        {
            get => _logoUrl;
            set { if (_logoUrl != value) { _logoUrl = value; OnPropertyChanged(); OnPropertyChanged(nameof(PrimaryLogoUrl)); OnPropertyChanged(nameof(LogosCount)); OnPropertyChanged(nameof(HasMultipleLogos)); } }
        }

        public string PrimaryLogoUrl
        {
            get
            {
                var list = GetLogoList();
                if (list.Count == 0) return LogoUrl ?? "";
                if (PreferredLogoIndex >= 0 && PreferredLogoIndex < list.Count) return list[PreferredLogoIndex];
                return list[0];
            }
        }

        public int LogosCount => GetLogoList().Count;
        public bool HasMultipleLogos => LogosCount > 1;

        public string GroupTitle
        {
            get => _groupTitle;
            set { if (_groupTitle != value) { _groupTitle = value; OnPropertyChanged(); OnPropertyChanged(nameof(HeroMetaSummary)); OnPropertyChanged(nameof(EpgDisplayText)); OnPropertyChanged(nameof(VodCardSubtitle)); } }
        }

        public string Category
        {
            get => _category;
            set
            {
                if (_category != value)
                {
                    _category = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(CleanName));
                    OnPropertyChanged(nameof(IsVodMedia));
                    OnPropertyChanged(nameof(IsLiveTvMedia));
                    OnPropertyChanged(nameof(HeroMetaSummary));
                }
            }
        }

        public string Language
        {
            get => _language;
            set
            {
                string normalized = NormalizeLanguage(value);
                if (_language != normalized)
                {
                    _language = normalized;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(LanguageDisplayName));
                    OnPropertyChanged(nameof(HeroMetaSummary));
                }
            }
        }

        public string LanguageDisplayName => GetLanguageDisplayName(Language);

        private static readonly Dictionary<string, string> IsoToDisplayName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "tr", "Türkçe" }, { "en", "English" }, { "de", "Deutsch" }, { "fr", "Français" }, { "es", "Español" },
            { "ru", "Русский" }, { "it", "Italiano" }, { "ar", "العربية" }, { "ku", "Kurdî" }, { "az", "Azərbaycan" },
            { "nl", "Nederlands" }, { "pt", "Português" }, { "zh", "中文" }, { "ja", "日本語" }, { "ko", "한국어" },
            { "pl", "Polski" }, { "uk", "Українська" }, { "el", "Ελληνικά" }, { "sv", "Svenska" }, { "ro", "Română" },
            { "hu", "Magyar" }, { "cs", "Čeština" }, { "bg", "Български" }, { "sr", "Srpski" }, { "hr", "Hrvatski" },
            { "und", "Bilinmiyor" }
        };

        public static string GetLanguageDisplayName(string isoCode)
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

        public static string NormalizeLanguage(string lang)
        {
            if (string.IsNullOrWhiteSpace(lang)) return "und";
            
            string lowerInput = lang.ToLowerInvariant();
            if (lowerInput.Contains("[de]") || lowerInput.Contains("(de)") || lowerInput.Contains(" deutsch ") || lowerInput.EndsWith(" de") || lowerInput.StartsWith("de ") || lowerInput.StartsWith("de•") || lowerInput.StartsWith("de-") || lowerInput.StartsWith("de:") || lowerInput.StartsWith("|de|")) return "de";
            if (lowerInput.Contains("[tr]") || lowerInput.Contains("(tr)") || lowerInput.Contains(" türk ") || lowerInput.Contains(" turkey ") || lowerInput.EndsWith(" tr") || lowerInput.StartsWith("tr ") || lowerInput.StartsWith("tr•") || lowerInput.StartsWith("tr-") || lowerInput.StartsWith("tr:") || lowerInput.StartsWith("|tr|") || lowerInput.StartsWith("┃tr┃")) return "tr";
            if (lowerInput.Contains("[en]") || lowerInput.Contains("(en)") || lowerInput.Contains(" english ") || lowerInput.EndsWith(" en") || lowerInput.StartsWith("en ") || lowerInput.StartsWith("en•") || lowerInput.StartsWith("en-") || lowerInput.StartsWith("en:") || lowerInput.StartsWith("|en|") || lowerInput.StartsWith("[us]") || lowerInput.StartsWith("[uk]")) return "en";
            if (lowerInput.Contains("[fr]") || lowerInput.Contains("(fr)") || lowerInput.Contains(" french ") || lowerInput.EndsWith(" fr") || lowerInput.StartsWith("fr ") || lowerInput.StartsWith("fr•") || lowerInput.StartsWith("fr-") || lowerInput.StartsWith("fr:") || lowerInput.StartsWith("|fr|")) return "fr";
            if (lowerInput.Contains("[es]") || lowerInput.Contains("(es)") || lowerInput.Contains(" spanish ") || lowerInput.Contains("españa") || lowerInput.EndsWith(" es") || lowerInput.StartsWith("es ") || lowerInput.StartsWith("es•") || lowerInput.StartsWith("es-") || lowerInput.StartsWith("es:") || lowerInput.StartsWith("|es|")) return "es";
            if (lowerInput.Contains("[it]") || lowerInput.Contains("(it)") || lowerInput.Contains(" italian ") || lowerInput.Contains("italia") || lowerInput.EndsWith(" it") || lowerInput.StartsWith("it ") || lowerInput.StartsWith("it•") || lowerInput.StartsWith("it-") || lowerInput.StartsWith("it:") || lowerInput.StartsWith("|it|")) return "it";
            if (lowerInput.Contains("[ru]") || lowerInput.Contains("(ru)") || lowerInput.Contains(" russian ") || lowerInput.Contains("rusya") || lowerInput.EndsWith(" ru") || lowerInput.StartsWith("ru ") || lowerInput.StartsWith("ru•") || lowerInput.StartsWith("ru-") || lowerInput.StartsWith("ru:") || lowerInput.StartsWith("|ru|")) return "ru";
            if (lowerInput.Contains("[ar]") || lowerInput.Contains("(ar)") || lowerInput.Contains(" arabic ") || lowerInput.Contains("عربي") || lowerInput.EndsWith(" ar") || lowerInput.StartsWith("ar ") || lowerInput.StartsWith("ar•") || lowerInput.StartsWith("ar-") || lowerInput.StartsWith("ar:") || lowerInput.StartsWith("|ar|")) return "ar";
            if (lowerInput.Contains("[nl]") || lowerInput.Contains("(nl)") || lowerInput.Contains(" dutch ") || lowerInput.Contains("nederland") || lowerInput.EndsWith(" nl") || lowerInput.StartsWith("nl ") || lowerInput.StartsWith("|nl|")) return "nl";
            if (lowerInput.Contains("[pt]") || lowerInput.Contains("(pt)") || lowerInput.Contains(" portuguese ") || lowerInput.Contains("portugal") || lowerInput.EndsWith(" pt") || lowerInput.StartsWith("pt ") || lowerInput.StartsWith("|pt|")) return "pt";

            var parts = lang.Split(new[] { ',', ' ', '[', ']', '(', ')' }, StringSplitOptions.RemoveEmptyEntries);
            var normalizedParts = new List<string>();
            foreach (var part in parts)
            {
                string norm = NormalizeSingleLanguage(part);
                if (norm != "und" && !normalizedParts.Contains(norm)) normalizedParts.Add(norm);
            }
            return normalizedParts.Count > 0 ? string.Join(",", normalizedParts) : "und";
        }

        public static string ExtractLanguageFromText(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return "und";
            string t = text.Trim();

            // Match patterns like: [TR], (TR), |TR|, ┃TR┃, DE•, DE:, TR:, EN:, ES:, FR:, IT:, RU:, AR:
            var m = Regex.Match(t, @"^(?:(?:\d+\.|\*|✨|┃)?\s*)?[\[|\(┃]([a-zA-Z]{2})[\]|\)┃]", RegexOptions.IgnoreCase);
            if (m.Success)
            {
                string code = NormalizeSingleLanguage(m.Groups[1].Value);
                if (code != "und") return code;
            }

            var mPrefix = Regex.Match(t, @"^(?:(?:\d+\.|\*|✨|┃)?\s*)?([a-zA-Z]{2})\s*[\•\:\-\|]", RegexOptions.IgnoreCase);
            if (mPrefix.Success)
            {
                string code = NormalizeSingleLanguage(mPrefix.Groups[1].Value);
                if (code != "und") return code;
            }

            // Word checks
            string lower = t.ToLowerInvariant();
            if (lower.Contains("türk") || lower.Contains("turk")) return "tr";
            if (lower.Contains("deutsch") || lower.Contains("germany") || lower.Contains("deutschland")) return "de";
            if (lower.Contains("english") || lower.Contains("ingiliz")) return "en";
            if (lower.Contains("españ") || lower.Contains("spain")) return "es";
            if (lower.Contains("français") || lower.Contains("france") || lower.Contains("french")) return "fr";
            if (lower.Contains("italy") || lower.Contains("italia") || lower.Contains("italiano")) return "it";
            if (lower.Contains("russia") || lower.Contains("rusya")) return "ru";
            if (lower.Contains("arabic") || lower.Contains("arapça") || lower.Contains("عربي")) return "ar";
            if (lower.Contains("azerba") || lower.Contains("azer") || lower.Contains("azeri")) return "az";

            return "und";
        }

        private static string NormalizeSingleLanguage(string lang)
        {
            if (string.IsNullOrWhiteSpace(lang)) return "und";
            string lower = lang.ToLower(new System.Globalization.CultureInfo("tr-TR")).Trim(' ', '[', ']', '(', ')');
            int parenIndex = lower.IndexOf('(');
            if (parenIndex > 0) lower = lower.Substring(0, parenIndex).Trim();
            string baseCode = lower;
            int separatorIndex = lower.IndexOfAny(new char[] { '-', '_', ' ' });
            if (separatorIndex > 0) baseCode = lower.Substring(0, separatorIndex).Trim();

            if (IsoToDisplayName.ContainsKey(baseCode)) return baseCode.ToLowerInvariant();
            if (lower.Contains("türk") || lower.Contains("turk") || lower.Contains("tr")) return "tr";
            if (lower.Contains("ingil") || lower.Contains("english") || lower.Contains("en")) return "en";
            if (lower.Contains("alman") || lower.Contains("deutsch") || lower.Contains("de")) return "de";
            if (lower.Contains("fransiz") || lower.Contains("french") || lower.Contains("français") || lower.Contains("fr")) return "fr";
            return "und";
        }

        public string SourceType
        {
            get => _sourceType;
            set { if (_sourceType != value) { _sourceType = value; OnPropertyChanged(); } }
        }

        public string PlaylistUrl
        {
            get => _playlistUrl;
            set { if (_playlistUrl != value) { _playlistUrl = value; OnPropertyChanged(); } }
        }

        public int M3uLineNumber
        {
            get => _m3uLineNumber;
            set { if (_m3uLineNumber != value) { _m3uLineNumber = value; OnPropertyChanged(); } }
        }

        public string RawM3uBlock
        {
            get => _rawM3uBlock;
            set { if (_rawM3uBlock != value) { _rawM3uBlock = value; OnPropertyChanged(); } }
        }

        public string CurrentEpgTitle
        {
            get => _currentEpgTitle;
            set { if (_currentEpgTitle != value) { _currentEpgTitle = value; OnPropertyChanged(); OnPropertyChanged(nameof(EpgDisplayText)); } }
        }

        public string CurrentEpgTime
        {
            get => _currentEpgTime;
            set { if (_currentEpgTime != value) { _currentEpgTime = value; OnPropertyChanged(); OnPropertyChanged(nameof(EpgDisplayText)); } }
        }

        public string EpgDisplayText
        {
            get
            {
                bool hasEpg = !string.IsNullOrWhiteSpace(CurrentEpgTitle) &&
                               CurrentEpgTitle != "Yükleniyor..." &&
                               CurrentEpgTitle != "Yayın akışı bilgisi yok";
                if (hasEpg)
                {
                    return !string.IsNullOrWhiteSpace(CurrentEpgTime) && CurrentEpgTime != "--:--"
                        ? $"{CurrentEpgTime} • {CurrentEpgTitle}"
                        : CurrentEpgTitle;
                }
                if (!string.IsNullOrWhiteSpace(Language) && !string.Equals(Language, "und", StringComparison.OrdinalIgnoreCase))
                    return $"{GroupTitle} • {LanguageDisplayName}";
                return GroupTitle;
            }
        }

        public string VodCardSubtitle
        {
            get
            {
                if (this is SeriesGroup) return GroupTitle;
                var parts = new List<string>();
                if (!string.IsNullOrWhiteSpace(MovieYear)) parts.Add(MovieYear);
                if (!string.IsNullOrWhiteSpace(GroupTitle) && !string.Equals(GroupTitle, "Genel", StringComparison.OrdinalIgnoreCase)) parts.Add(GroupTitle);
                else if (!string.IsNullOrWhiteSpace(Category)) parts.Add(Category);
                return parts.Count > 0 ? string.Join(" • ", parts) : "VOD İçerik";
            }
        }

        public string ImdbBadgeText => HasImdbRating ? $"★ {ImdbRating}" : "";

        public bool HasImdb => !string.IsNullOrEmpty(ImdbId);
        public bool HasImdbRating => !string.IsNullOrWhiteSpace(ImdbRating);
        public bool HasMovieYear => !string.IsNullOrEmpty(MovieYear);
        public bool HasMovieGenre => !string.IsNullOrEmpty(MovieGenre);
        public bool HasOverview => !string.IsNullOrWhiteSpace(Overview);
        public bool HasCast => !string.IsNullOrWhiteSpace(Cast);

        public bool IsVodMedia
        {
            get
            {
                if (this is SeriesGroup) return true;
                string c = (Category ?? "").Trim().ToLowerInvariant();
                return c == "film" || c == "movie" || c == "filmler" || c == "movies" || c == "vod" ||
                       c == "dizi" || c == "series" || c == "diziler" ||
                       c.Contains("film") || c.Contains("movie") || c.Contains("dizi") || c.Contains("series");
            }
        }

        public bool IsLiveTvMedia => !IsVodMedia;

        public string HeroMetaSummary
        {
            get
            {
                var parts = new List<string>();
                if (!string.IsNullOrWhiteSpace(Category)) parts.Add(Category);
                if (this is SeriesGroup && !string.IsNullOrWhiteSpace(GroupTitle)) parts.Add(GroupTitle);
                else if (!string.IsNullOrWhiteSpace(GroupTitle) && !string.Equals(GroupTitle, "Genel", StringComparison.OrdinalIgnoreCase)) parts.Add(GroupTitle);
                if (!string.IsNullOrWhiteSpace(MovieYear)) parts.Add(MovieYear);
                if (!string.IsNullOrWhiteSpace(Language) && !string.Equals(Language, "und", StringComparison.OrdinalIgnoreCase)) parts.Add(LanguageDisplayName);
                return string.Join("  •  ", parts);
            }
        }

        // Smart Extraction Logic
        private string? _cachedCleanName;
        public string CleanName
        {
            get
            {
                if (_cachedCleanName != null) return _cachedCleanName;
                _cachedCleanName = string.IsNullOrWhiteSpace(Name) ? "" : StreamMesh.Core.Media.ChannelUtils.GetCleanName(Name);
                return _cachedCleanName;
            }
        }

        public int SeasonNumber => ParsedMovieDetails.Season;
        public int EpisodeNumber => ParsedMovieDetails.Episode;
        public string SeriesBaseName => ParsedMovieDetails.SeriesTitle;

        public string ImdbRating => !string.IsNullOrWhiteSpace(_imdbRatingValue) ? _imdbRatingValue : ParsedMovieDetails.ImdbRating;
        public string MovieYear => !string.IsNullOrWhiteSpace(_releaseYear) ? _releaseYear : ParsedMovieDetails.MovieYear;
        public string MovieGenre => ParsedMovieDetails.MovieGenre;

        private string? _lastNameForParsing;
        private MovieDetails? _cachedDetails;

        private MovieDetails ParsedMovieDetails
        {
            get
            {
                if (_lastNameForParsing == Name && _cachedDetails != null) return _cachedDetails;
                _lastNameForParsing = Name;
                _cachedDetails = ParseNameDetails(Name);
                return _cachedDetails;
            }
        }

        private class MovieDetails
        {
            public string CleanName { get; set; } = "";
            public string SeriesTitle { get; set; } = "";
            public int Season { get; set; } = 0;
            public int Episode { get; set; } = 0;
            public string ImdbRating { get; set; } = "";
            public string MovieYear { get; set; } = "";
            public string MovieGenre { get; set; } = "";
        }

        private MovieDetails ParseNameDetails(string rawName)
        {
            var details = new MovieDetails { CleanName = rawName ?? "", SeriesTitle = rawName ?? "" };
            if (string.IsNullOrEmpty(rawName)) return details;

            string working = rawName;

            // IMDb
            var imdbMatch = Regex.Match(working, @"\((?:[★\*]|imdb)[:\-\s]?(\d+(?:\.\d+)?)\)", RegexOptions.IgnoreCase);
            if (imdbMatch.Success) { details.ImdbRating = imdbMatch.Groups[1].Value; working = working.Replace(imdbMatch.Value, ""); }

            // Year
            var yearMatch = Regex.Match(working, @"\((19\d{2}|20\d{2})\)");
            if (yearMatch.Success) { details.MovieYear = yearMatch.Groups[1].Value; working = working.Replace(yearMatch.Value, ""); }

            // S01E01, 1x01, 1. Sezon 78. Bölüm, 78. Bölüm, 78.Bolum, Bolum 78, vb.
            // Kritik: 'bölüm' veya 'sezon' ibaresi olmadan sadece tek başına geçen sayılar (Sinema 1001, Kanal 24 vb.) asla dizi bölümü sayılmaz!
            var seriesMatch = Regex.Match(working, @"(?i)\bs(\d+)\s*e(\d+)\b|\b(\d+)x(\d+)\b|(?:(\d+)\.\s*sezon\s*)?(?:bölüm|bolum|\bep\b|\bpart\b)\s*(\d+)|(?:(\d+)\.\s*sezon)");
            if (seriesMatch.Success)
            {
                if (!string.IsNullOrEmpty(seriesMatch.Groups[1].Value))
                {
                    int.TryParse(seriesMatch.Groups[1].Value, out int s); details.Season = s;
                    int.TryParse(seriesMatch.Groups[2].Value, out int e); details.Episode = e;
                }
                else if (!string.IsNullOrEmpty(seriesMatch.Groups[3].Value))
                {
                    int.TryParse(seriesMatch.Groups[3].Value, out int s); details.Season = s;
                    int.TryParse(seriesMatch.Groups[4].Value, out int e); details.Episode = e;
                }
                else if (!string.IsNullOrEmpty(seriesMatch.Groups[6].Value))
                {
                    if (!string.IsNullOrEmpty(seriesMatch.Groups[5].Value))
                    {
                        int.TryParse(seriesMatch.Groups[5].Value, out int s); details.Season = s;
                    }
                    else
                    {
                        details.Season = 1;
                    }
                    int.TryParse(seriesMatch.Groups[6].Value, out int e); details.Episode = e;
                }
                else if (!string.IsNullOrEmpty(seriesMatch.Groups[7].Value))
                {
                    int.TryParse(seriesMatch.Groups[7].Value, out int s); details.Season = s;
                    details.Episode = 1;
                }
                string prefix = working.Substring(0, seriesMatch.Index).Trim(' ', '-', '_', ':', '\'', '"', '`', '’', '‘', '“', '”');
                if (!string.IsNullOrWhiteSpace(prefix))
                {
                    details.SeriesTitle = prefix;
                }
                else if (!string.IsNullOrWhiteSpace(GroupTitle) && GroupTitle != "Dizi" && GroupTitle != "Genel" && GroupTitle != "TV")
                {
                    details.SeriesTitle = GroupTitle;
                }
            }
            else if (!string.IsNullOrWhiteSpace(GroupTitle) && GroupTitle != "Dizi" && GroupTitle != "Genel" && GroupTitle != "TV" && string.Equals(Category, "Dizi", StringComparison.OrdinalIgnoreCase))
            {
                details.SeriesTitle = GroupTitle;
            }

            working = Regex.Replace(working, @"\s+", " ").Trim(' ', ':', '-', '(', ')', '\'', '"', '`', '’', '‘', '“', '”');
            details.CleanName = string.IsNullOrWhiteSpace(working) ? rawName : working;
            return details;
        }

        public override string ToString() => $"{Name} ({GroupTitle})";

        // Advanced Multi-Source & Multi-Alternative Helpers
        public List<string> GetNamesList()
        {
            if (string.IsNullOrWhiteSpace(Name)) return new List<string>();
            return Name.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                       .Select(n => n.Trim())
                       .Where(n => !string.IsNullOrEmpty(n))
                       .Distinct(StringComparer.OrdinalIgnoreCase)
                       .ToList();
        }

        public List<string> GetUrlList()
        {
            if (string.IsNullOrWhiteSpace(Url)) return new List<string>();

            if (Url.Contains("||"))
            {
                return Url.Split(new[] { "||" }, StringSplitOptions.RemoveEmptyEntries)
                          .Select(u => u.Trim())
                          .Where(u => !string.IsNullOrEmpty(u))
                          .Distinct(StringComparer.OrdinalIgnoreCase)
                          .ToList();
            }

            if (!Url.Contains(',')) return new List<string> { Url.Trim() };

            var rawParts = Url.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
            var result = new List<string>();
            string current = "";

            foreach (var part in rawParts)
            {
                string trimmed = part.Trim();
                if (Regex.IsMatch(trimmed, @"^(https?://|acestream://|geil://|stalker://|rtmp://|rtsp://|mms://|[a-fA-F0-9]{40}$)", RegexOptions.IgnoreCase))
                {
                    if (!string.IsNullOrEmpty(current))
                    {
                        result.Add(current);
                    }
                    current = trimmed;
                }
                else
                {
                    if (string.IsNullOrEmpty(current)) current = trimmed;
                    else current += "," + trimmed;
                }
            }
            if (!string.IsNullOrEmpty(current)) result.Add(current);

            return result.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        public List<string> GetOrderedUrlList()
        {
            var list = GetUrlList();
            if (list.Count <= 1) return list;

            int primaryIdx = (PreferredUrlIndex >= 0 && PreferredUrlIndex < list.Count) ? PreferredUrlIndex : 0;
            if (primaryIdx == 0) return list;

            var ordered = new List<string> { list[primaryIdx] };
            for (int i = 0; i < list.Count; i++)
            {
                if (i != primaryIdx) ordered.Add(list[i]);
            }
            return ordered;
        }

        public List<string> GetLogoList()
        {
            if (string.IsNullOrWhiteSpace(LogoUrl)) return new List<string>();
            return LogoUrl.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                          .Select(l => l.Trim())
                          .Where(l => !string.IsNullOrEmpty(l))
                          .Distinct(StringComparer.OrdinalIgnoreCase)
                          .ToList();
        }

        public List<string> GetEpgIdList()
        {
            if (string.IsNullOrWhiteSpace(EpgId)) return new List<string>();
            return EpgId.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                        .Select(e => e.Trim())
                        .Where(e => !string.IsNullOrEmpty(e))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
        }

        public void AddAlternativeName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return;
            var list = GetNamesList();
            if (!list.Contains(name.Trim(), StringComparer.OrdinalIgnoreCase))
            {
                list.Add(name.Trim());
                Name = string.Join(", ", list);
            }
        }

        public void AddAlternativeUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return;
            var list = GetUrlList();
            if (!list.Contains(url.Trim(), StringComparer.OrdinalIgnoreCase))
            {
                list.Add(url.Trim());
                Url = string.Join(",", list);
            }
        }

        public void AddAlternativeLogo(string logoUrl)
        {
            if (string.IsNullOrWhiteSpace(logoUrl)) return;
            var list = GetLogoList();
            if (!list.Contains(logoUrl.Trim(), StringComparer.OrdinalIgnoreCase))
            {
                list.Add(logoUrl.Trim());
                LogoUrl = string.Join(",", list);
            }
        }

        public void AddAlternativeEpgId(string epgId)
        {
            if (string.IsNullOrWhiteSpace(epgId)) return;
            var list = GetEpgIdList();
            if (!list.Contains(epgId.Trim(), StringComparer.OrdinalIgnoreCase))
            {
                list.Add(epgId.Trim());
                EpgId = string.Join(",", list);
            }
        }

        public void AddAlternativePlaylistUrl(string playlistUrl)
        {
            if (string.IsNullOrWhiteSpace(playlistUrl)) return;
            var list = (PlaylistUrl ?? "").Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
                                          .Select(p => p.Trim())
                                          .Where(p => !string.IsNullOrEmpty(p))
                                          .ToList();
            if (!list.Contains(playlistUrl.Trim(), StringComparer.OrdinalIgnoreCase))
            {
                list.Add(playlistUrl.Trim());
                PlaylistUrl = string.Join(",", list);
            }
        }

        public void MergeWith(Channel other)
        {
            if (other == null) return;

            string savedPrimaryName = PrimaryName;
            string savedPrimaryUrl = PrimaryUrl;
            string savedPrimaryLogo = PrimaryLogoUrl;

            // 1. Merge Names
            foreach (var n in other.GetNamesList()) AddAlternativeName(n);

            // 2. Merge URLs
            foreach (var u in other.GetUrlList()) AddAlternativeUrl(u);

            // 3. Merge Logos
            foreach (var l in other.GetLogoList()) AddAlternativeLogo(l);

            // 4. Merge EPG IDs
            foreach (var e in other.GetEpgIdList()) AddAlternativeEpgId(e);

            // 5. Merge Playlist Sources
            if (!string.IsNullOrWhiteSpace(other.PlaylistUrl))
            {
                var otherSources = other.PlaylistUrl.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries);
                foreach (var s in otherSources) AddAlternativePlaylistUrl(s);
            }

            // Restore / re-anchor preferred indices
            if (!string.IsNullOrEmpty(savedPrimaryName))
            {
                var names = GetNamesList();
                int idx = names.FindIndex(x => string.Equals(x, savedPrimaryName, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0) PreferredNameIndex = idx;
            }

            if (!string.IsNullOrEmpty(savedPrimaryUrl))
            {
                var urls = GetUrlList();
                int idx = urls.FindIndex(x => string.Equals(x, savedPrimaryUrl, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0) PreferredUrlIndex = idx;
            }

            if (!string.IsNullOrEmpty(savedPrimaryLogo))
            {
                var logos = GetLogoList();
                int idx = logos.FindIndex(x => string.Equals(x, savedPrimaryLogo, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0) PreferredLogoIndex = idx;
            }
            else if (!string.IsNullOrWhiteSpace(other.PrimaryLogoUrl))
            {
                var logos = GetLogoList();
                int idx = logos.FindIndex(x => string.Equals(x, other.PrimaryLogoUrl, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0) PreferredLogoIndex = idx;
            }

            // 5. Merge Metadata if missing
            if (string.IsNullOrWhiteSpace(ImdbId) && !string.IsNullOrWhiteSpace(other.ImdbId)) ImdbId = other.ImdbId;
            if (string.IsNullOrWhiteSpace(ImdbRatingValue) && !string.IsNullOrWhiteSpace(other.ImdbRatingValue)) ImdbRatingValue = other.ImdbRatingValue;
            if (string.IsNullOrWhiteSpace(ReleaseYear) && !string.IsNullOrWhiteSpace(other.ReleaseYear)) ReleaseYear = other.ReleaseYear;
            if (string.IsNullOrWhiteSpace(Overview) && !string.IsNullOrWhiteSpace(other.Overview)) Overview = other.Overview;
            if (string.IsNullOrWhiteSpace(BackdropUrl) && !string.IsNullOrWhiteSpace(other.BackdropUrl)) BackdropUrl = other.BackdropUrl;
            if (string.IsNullOrWhiteSpace(Cast) && !string.IsNullOrWhiteSpace(other.Cast)) Cast = other.Cast;
            if ((string.IsNullOrWhiteSpace(Category) || Category == "TV") && !string.IsNullOrWhiteSpace(other.Category) && other.Category != "TV") Category = other.Category;
            if ((string.IsNullOrWhiteSpace(Language) || Language == "und") && !string.IsNullOrWhiteSpace(other.Language) && other.Language != "und") Language = other.Language;
            if (string.IsNullOrWhiteSpace(GroupTitle) && !string.IsNullOrWhiteSpace(other.GroupTitle)) GroupTitle = other.GroupTitle;
            if (string.IsNullOrWhiteSpace(HttpUserAgent) && !string.IsNullOrWhiteSpace(other.HttpUserAgent)) HttpUserAgent = other.HttpUserAgent;
            if (string.IsNullOrWhiteSpace(HttpReferer) && !string.IsNullOrWhiteSpace(other.HttpReferer)) HttpReferer = other.HttpReferer;
            if (string.IsNullOrWhiteSpace(HttpCookie) && !string.IsNullOrWhiteSpace(other.HttpCookie)) HttpCookie = other.HttpCookie;
            if (string.IsNullOrWhiteSpace(HttpOrigin) && !string.IsNullOrWhiteSpace(other.HttpOrigin)) HttpOrigin = other.HttpOrigin;
            if (string.IsNullOrWhiteSpace(Notes) && !string.IsNullOrWhiteSpace(other.Notes)) Notes = other.Notes;
            if (other.IsPremium) IsPremium = true;
            if (other.CustomHeaders != null)
            {
                foreach (var kv in other.CustomHeaders)
                {
                    if (!CustomHeaders.ContainsKey(kv.Key)) CustomHeaders[kv.Key] = kv.Value;
                }
            }

            // 6. Merge Lock States & User Data
            if (other.IsEpgLocked) IsEpgLocked = true;
            if (other.IsLocked) IsLocked = true;
            if (other.IsFavorite) IsFavorite = true;
            if (other.IsWatched) IsWatched = true;
            if (other.IsVerified) IsVerified = true;
            if (other.PersonalWatchCount > PersonalWatchCount) PersonalWatchCount = other.PersonalWatchCount;
            if (other.LastPositionMs > LastPositionMs) LastPositionMs = other.LastPositionMs;

            // 7. Merge Diagnostic & Source M3U Info
            if (string.IsNullOrEmpty(PlaylistUrl) && !string.IsNullOrEmpty(other.PlaylistUrl))
                PlaylistUrl = other.PlaylistUrl;
            if (M3uLineNumber <= 0 && other.M3uLineNumber > 0)
                M3uLineNumber = other.M3uLineNumber;
            if (string.IsNullOrEmpty(RawM3uBlock) && !string.IsNullOrEmpty(other.RawM3uBlock))
                RawM3uBlock = other.RawM3uBlock;
            else if (!string.IsNullOrEmpty(other.RawM3uBlock) && !RawM3uBlock.Contains(other.RawM3uBlock))
                RawM3uBlock = $"{RawM3uBlock}\n---\n{other.RawM3uBlock}";
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        protected void OnPropertyChanged([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
