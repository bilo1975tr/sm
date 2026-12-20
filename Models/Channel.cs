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

        public int SourcesCount => GetUrlList().Count;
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
            set { if (_groupTitle != value) { _groupTitle = value; _lastNameForParsing = null; OnPropertyChanged(); OnPropertyChanged(nameof(HeroMetaSummary)); OnPropertyChanged(nameof(EpgDisplayText)); OnPropertyChanged(nameof(VodCardSubtitle)); OnPropertyChanged(nameof(SeriesBaseName)); } }
        }

        public string Category
        {
            get => _category;
            set
            {
                if (_category != value)
                {
                    _category = value;
                    _lastNameForParsing = null;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(CleanName));
                    OnPropertyChanged(nameof(SeriesBaseName));
                    OnPropertyChanged(nameof(SeasonNumber));
                    OnPropertyChanged(nameof(EpisodeNumber));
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

        public static string GetLanguageDisplayName(string isoCode)
            => StreamMesh.Core.Media.Ai.OfflineLanguageDetector.GetDisplayName(isoCode);

        public static string NormalizeLanguage(string lang)
            => StreamMesh.Core.Media.Ai.OfflineLanguageDetector.NormalizeLanguageInput(lang);

        public static string ExtractLanguageFromText(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return "und";
            var res = StreamMesh.Core.Media.Ai.OfflineLanguageDetector.Detect(text, null, null, null, null, null);
            return res.IsoCode;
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

        private static readonly Regex ImdbRatingRegex = new Regex(@"\((?:[★\*]|imdb)[:\-\s]?(\d+(?:\.\d+)?)\)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex ReleaseYearRegex = new Regex(@"\((19\d{2}|20\d{2})\)", RegexOptions.Compiled);
        private static readonly Regex SeriesEpisodeRegex = new Regex(@"\bs(\d+)\s*e(\d+)\b|\b(\d+)x(\d+)\b|(?:(\d+)\.?\s*(?:sezon|staffel)\s*)?(?:bölüm|bolum|folge|episode|\bep\b|\bpart\b|kısım|kisim)\s*(\d+)|(?:(\d+)\.?\s*(?:sezon|staffel))", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private MovieDetails ParseNameDetails(string rawName)
        {
            var details = new MovieDetails { CleanName = rawName ?? "", SeriesTitle = rawName ?? "" };
            if (string.IsNullOrEmpty(rawName)) return details;

            string working = rawName;

            // IMDb
            var imdbMatch = ImdbRatingRegex.Match(working);
            if (imdbMatch.Success) { details.ImdbRating = imdbMatch.Groups[1].Value; working = working.Replace(imdbMatch.Value, ""); }

            // Year
            var yearMatch = ReleaseYearRegex.Match(working);
            if (yearMatch.Success) { details.MovieYear = yearMatch.Groups[1].Value; working = working.Replace(yearMatch.Value, ""); }

            bool isMovieContext = (!string.IsNullOrWhiteSpace(Category) && (Category.Contains("film", StringComparison.OrdinalIgnoreCase) || Category.Contains("movie", StringComparison.OrdinalIgnoreCase))) ||
                                  StreamMesh.Core.Media.Ai.MediaIntelligenceEngine.IsMovieGroupTitle(GroupTitle) ||
                                  StreamMesh.Core.Media.Ai.MediaIntelligenceEngine.IsLikelyMovieFranchiseOrSequel(working, GroupTitle);

            // S01E01, 1x01, 1. Sezon 78. Bölüm, Staffel 1 Folge 2, Episode 5 vb.
            var seriesMatch = SeriesEpisodeRegex.Match(working);
            bool acceptSeriesMatch = seriesMatch.Success;
            if (acceptSeriesMatch)
            {
                // Ignore square movie titles like "10x10" (when S == E >= 5 and no leading zero on episode)
                if (!string.IsNullOrEmpty(seriesMatch.Groups[3].Value) && !string.IsNullOrEmpty(seriesMatch.Groups[4].Value))
                {
                    int.TryParse(seriesMatch.Groups[3].Value, out int sTest);
                    int.TryParse(seriesMatch.Groups[4].Value, out int eTest);
                    string eRaw = seriesMatch.Groups[4].Value;
                    if (isMovieContext || (sTest == eTest && sTest >= 5 && !eRaw.StartsWith("0")) || sTest > 30)
                    {
                        acceptSeriesMatch = false;
                    }
                }
                // Ignore "Part 1/2", "Bölüm 1/2", "Kısım 1/2" on movies/franchises (e.g. Harry Potter Deathly Hallows Part 1, Dune Part 2)
                else if (isMovieContext && string.IsNullOrEmpty(seriesMatch.Groups[1].Value) && string.IsNullOrEmpty(seriesMatch.Groups[5].Value) && string.IsNullOrEmpty(seriesMatch.Groups[7].Value))
                {
                    if (int.TryParse(seriesMatch.Groups[6].Value, out int pNum) && pNum <= 3)
                    {
                        acceptSeriesMatch = false;
                    }
                }
            }

            if (acceptSeriesMatch)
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
                else if (!IsGenericSeriesGroup(GroupTitle))
                {
                    details.SeriesTitle = GroupTitle;
                }
            }
            else if (string.Equals(Category, "Dizi", StringComparison.OrdinalIgnoreCase))
            {
                bool grpValid = !IsGenericSeriesGroup(GroupTitle);
                string trimmedGrp = (GroupTitle ?? "").Trim();

                if (grpValid && working.StartsWith(trimmedGrp, StringComparison.OrdinalIgnoreCase))
                {
                    details.SeriesTitle = trimmedGrp;
                }
                else
                {
                    int dashIdx = working.IndexOf(" - ", StringComparison.Ordinal);
                    var numMatch = Regex.Match(working, @"^(.{5,}?)\s+(\d{1,3})$");
                    if (dashIdx >= 3)
                    {
                        string leftPrefix = working.Substring(0, dashIdx).Trim();
                        if (!string.Equals(leftPrefix, "GEIL.TO", StringComparison.OrdinalIgnoreCase) && leftPrefix.Length <= 65)
                        {
                            details.SeriesTitle = leftPrefix;
                        }
                        else if (grpValid)
                        {
                            details.SeriesTitle = trimmedGrp;
                        }
                    }
                    else if (numMatch.Success && !Regex.IsMatch(numMatch.Groups[1].Value, @"(?i)\b(tv|kanal|sport|sports|haber|news|hd|4k)\b"))
                    {
                        details.SeriesTitle = numMatch.Groups[1].Value.Trim();
                        if (int.TryParse(numMatch.Groups[2].Value, out int epN))
                        {
                            details.Season = 1;
                            details.Episode = epN;
                        }
                    }
                    else if (grpValid)
                    {
                        details.SeriesTitle = trimmedGrp;
                    }
                }
            }

            working = Regex.Replace(working, @"\s+", " ").Trim(' ', ':', '-', '(', ')', '\'', '"', '`', '’', '‘', '“', '”');
            details.CleanName = string.IsNullOrWhiteSpace(working) ? rawName : working;
            return details;
        }

        private static bool IsGenericSeriesGroup(string? grp)
            => StreamMesh.Core.Media.Ai.MediaIntelligenceEngine.IsGenericOrMovieGroupTitle(grp);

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
            string trimmed = url.Trim();
            var list = GetUrlList();
            if (!list.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
            {
                list.Add(trimmed);
                bool usePipeDelimiter = (!string.IsNullOrEmpty(_url) && _url.Contains("||")) || list.Any(u => u.Contains(','));
                Url = string.Join(usePipeDelimiter ? "||" : ",", list);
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
