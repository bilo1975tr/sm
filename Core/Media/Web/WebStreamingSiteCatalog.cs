using System;
using System.Collections.Generic;
using System.Linq;

namespace StreamMesh.Core.Media.Web
{
    public static class WebStreamingSiteCatalog
    {
        public static List<WebStreamingSiteProfile> GetBuiltInTurkishSites()
        {
            return new List<WebStreamingSiteProfile>
            {
                new WebStreamingSiteProfile
                {
                    SiteId = "tr_filmdozu",
                    DisplayName = "FilmDozu",
                    BaseUrl = "https://filmdozu.net",
                    MirrorUrls = new List<string> { "https://filmdozu.net", "https://filmdozu.com" },
                    DefaultLanguage = "tr",
                    AdapterKey = "tr_wordpress",
                    IsBuiltIn = true,
                    SupportsMovies = true,
                    SupportsSeries = false,
                    MoviePaths = new List<string> { "/", "/dublaj/", "/altyazili/" },
                    SearchPathTemplate = "/?s={query}",
                    AiNotes = "Türkçe dublaj ve altyazılı güncel filmler (Vidmoly / OK.ru)."
                },
                new WebStreamingSiteProfile
                {
                    SiteId = "tr_diziyou",
                    DisplayName = "Diziyou",
                    BaseUrl = "https://www.diziyou.love",
                    MirrorUrls = new List<string> { "https://www.diziyou.love", "https://www.diziyou.co" },
                    DefaultLanguage = "tr",
                    AdapterKey = "tr_diziyou",
                    IsBuiltIn = true,
                    SupportsMovies = false,
                    SupportsSeries = true,
                    SeriesPaths = new List<string> { "/", "/dizi-arsivi/" },
                    SearchPathTemplate = "/?s={query}",
                    AiNotes = "Türkçe dublaj ve altyazılı yabancı dizi bölümleri (doğrudan HLS akışları)."
                },
                new WebStreamingSiteProfile
                {
                    SiteId = "tr_sezonlukdizi",
                    DisplayName = "SezonlukDizi",
                    BaseUrl = "https://sezonlukdizi.cc",
                    MirrorUrls = new List<string> { "https://sezonlukdizi.cc", "https://sezonlukdizi6.com", "https://sezonlukdizi.vip" },
                    DefaultLanguage = "tr",
                    AdapterKey = "tr_sezonlukdizi",
                    IsBuiltIn = true,
                    SupportsMovies = false,
                    SupportsSeries = true,
                    SeriesPaths = new List<string> { "/", "/diziler.asp" },
                    SearchPathTemplate = "/diziler.asp?adi={query}",
                    AiNotes = "Türkçe sezonluk yabancı & yerli dizi bölümleri."
                },
                new WebStreamingSiteProfile
                {
                    SiteId = "tr_hdfilmcehennemi",
                    DisplayName = "HDFilmCehennemi",
                    BaseUrl = "https://www.hdfilmcehennemi.nl",
                    MirrorUrls = new List<string> { "https://www.hdfilmcehennemi.nl", "https://www.hdfilmcehennemi.ws", "https://www.hdfilmcehennemi.sh", "https://www.hdfilmcehennemi.cx", "https://hdfilmcehennemi.lol" },
                    DefaultLanguage = "tr",
                    AdapterKey = "tr_wordpress",
                    IsBuiltIn = true,
                    SupportsMovies = true,
                    SupportsSeries = true,
                    MoviePaths = new List<string> { "/", "/yabanci-film-izle/", "/turkce-dublaj-izle/" },
                    SeriesPaths = new List<string> { "/dizi/", "/yabanci-dizi-izle/" },
                    SearchPathTemplate = "/arama?q={query}",
                    AiNotes = "Türkçe dublaj ve altyazılı film & dizi kataloğu."
                },
                new WebStreamingSiteProfile
                {
                    SiteId = "tr_filmmakinesi",
                    DisplayName = "FilmMakinesi",
                    BaseUrl = "https://filmmakinesi.de",
                    MirrorUrls = new List<string> { "https://filmmakinesi.de", "https://filmmakinesi.to", "https://filmmakinesi.tv" },
                    DefaultLanguage = "tr",
                    AdapterKey = "tr_wordpress",
                    IsBuiltIn = true,
                    SupportsMovies = true,
                    SupportsSeries = true,
                    MoviePaths = new List<string> { "/", "/filmler/", "/yabanci-filmler/" },
                    SeriesPaths = new List<string> { "/diziler/" },
                    SearchPathTemplate = "/?s={query}",
                    AiNotes = "Türkçe yüksek kaliteli film ve dizi arşivi."
                },
                new WebStreamingSiteProfile
                {
                    SiteId = "tr_hdfilmkedisi",
                    DisplayName = "HDFilmKedisi",
                    BaseUrl = "https://hdfilmkedisi.com",
                    MirrorUrls = new List<string> { "https://hdfilmkedisi.com" },
                    DefaultLanguage = "tr",
                    AdapterKey = "tr_hdfilmkedisi",
                    IsBuiltIn = true,
                    SupportsMovies = true,
                    SupportsSeries = true,
                    MoviePaths = new List<string> { "/", "/filmler" },
                    SeriesPaths = new List<string> { "/diziler" },
                    SearchPathTemplate = "/?s={query}",
                    AiNotes = "Türkçe film ve dizi arşivi (bazı kaynaklar üyelik isteyebilir)."
                },
                new WebStreamingSiteProfile
                {
                    SiteId = "tr_fullhdfilmizlesene",
                    DisplayName = "FullHDFilmizlesene",
                    BaseUrl = "https://www.fullhdfilmizlesene.now",
                    MirrorUrls = new List<string> { "https://www.fullhdfilmizlesene.now", "https://www.fullhdfilmizlesene.tv", "https://www.fullhdfilmizlesene.de", "https://www.fullhdfilmizlesene.so" },
                    DefaultLanguage = "tr",
                    AdapterKey = "tr_wordpress",
                    IsBuiltIn = true,
                    SupportsMovies = true,
                    SupportsSeries = false,
                    MoviePaths = new List<string> { "/", "/filmizle/turkce-dublaj-film-izle/" },
                    SearchPathTemplate = "/arama/{query}",
                    AiNotes = "Türkçe çoklu embed kaynaklı film arşivi."
                },
                new WebStreamingSiteProfile
                {
                    SiteId = "tr_artidijitalmedya",
                    DisplayName = "Artı Dijital Medya",
                    BaseUrl = "https://artidijitalmedya.com",
                    MirrorUrls = new List<string> { "https://artidijitalmedya.com" },
                    DefaultLanguage = "tr",
                    AdapterKey = "tr_livetv_spa",
                    IsBuiltIn = true,
                    SupportsMovies = false,
                    SupportsSeries = false,
                    SupportsLiveTv = true,
                    LivePaths = new List<string> { "/", "/kanallar" },
                    SearchPathTemplate = "/?s={query}",
                    AiNotes = "Türkçe ulusal ve yerel canlı TV kanalları (tek ve doğrudan HLS akışları)."
                }
            };
        }

        public static List<WebStreamingSiteProfile> GetBuiltInGermanSites()
        {
            return new List<WebStreamingSiteProfile>
            {
                new WebStreamingSiteProfile
                {
                    SiteId = "de_serienstream",
                    DisplayName = "SerienStream (S.to)",
                    BaseUrl = "https://serienstream.to",
                    MirrorUrls = new List<string> { "https://serienstream.to", "http://186.2.175.5", "https://s.to" },
                    DefaultLanguage = "de",
                    AdapterKey = "de_serienstream",
                    IsBuiltIn = true,
                    SupportsMovies = false,
                    SupportsSeries = true,
                    SeriesPaths = new List<string> { "/", "/serien", "/beliebte-serien" },
                    SearchPathTemplate = "/search?q={query}",
                    AiNotes = "Almanca sezon/bölüm ağacı ve Deutsch/GerSub hoster yönlendirmeleri."
                },
                new WebStreamingSiteProfile
                {
                    SiteId = "de_filmo",
                    DisplayName = "Filmo.to",
                    BaseUrl = "https://filmo.to",
                    MirrorUrls = new List<string> { "https://filmo.to" },
                    DefaultLanguage = "de",
                    AdapterKey = "de_filmo",
                    IsBuiltIn = true,
                    SupportsMovies = true,
                    SupportsSeries = false,
                    MoviePaths = new List<string> { "/movies?lang=de", "/movies", "/popular" },
                    SearchPathTemplate = "/search?q={query}",
                    AiNotes = "Almanca film kataloğu."
                },
                new WebStreamingSiteProfile
                {
                    SiteId = "de_filmpalast",
                    DisplayName = "Filmpalast",
                    BaseUrl = "https://filmpalast.to",
                    MirrorUrls = new List<string> { "https://filmpalast.to" },
                    DefaultLanguage = "de",
                    AdapterKey = "de_generic",
                    IsBuiltIn = true,
                    SupportsMovies = true,
                    SupportsSeries = true,
                    MoviePaths = new List<string> { "/", "/movies/new", "/movies/top" },
                    SeriesPaths = new List<string> { "/serien/view" },
                    SearchPathTemplate = "/search/title/{query}",
                    AiNotes = "Almanca FilmPalast film ve dizi akış arşivi."
                },
                new WebStreamingSiteProfile
                {
                    SiteId = "de_kinoger",
                    DisplayName = "KinoGer",
                    BaseUrl = "https://kinoger.com",
                    MirrorUrls = new List<string> { "https://kinoger.com", "https://kinoger.to" },
                    DefaultLanguage = "de",
                    AdapterKey = "de_kinoger",
                    IsBuiltIn = true,
                    SupportsMovies = true,
                    SupportsSeries = true,
                    MoviePaths = new List<string> { "/", "/page/2/" },
                    SeriesPaths = new List<string> { "/stream/serie/" },
                    SearchPathTemplate = "/?do=search&subaction=search&story={query}",
                    AiNotes = "Almanca çoklu hoster film ve dizi akışları (Dropload/Kinoger)."
                },
                new WebStreamingSiteProfile
                {
                    SiteId = "de_megakino",
                    DisplayName = "MegaKino",
                    BaseUrl = "https://megakino31.com",
                    MirrorUrls = new List<string> { "https://megakino31.com", "https://megakino.co" },
                    DefaultLanguage = "de",
                    AdapterKey = "de_megakino",
                    IsBuiltIn = true,
                    SupportsMovies = true,
                    SupportsSeries = true,
                    MoviePaths = new List<string> { "/films/", "/" },
                    SeriesPaths = new List<string> { "/serials/" },
                    SearchPathTemplate = "/?do=search&subaction=search&story={query}",
                    AiNotes = "Almanca film/dizi çoklu hoster akışları."
                },
                new WebStreamingSiteProfile
                {
                    SiteId = "de_streamkiste",
                    DisplayName = "StreamKiste",
                    BaseUrl = "https://streamkiste.love",
                    MirrorUrls = new List<string> { "https://streamkiste.love", "https://streamkiste.tv" },
                    DefaultLanguage = "de",
                    AdapterKey = "de_generic",
                    IsBuiltIn = true,
                    SupportsMovies = true,
                    SupportsSeries = true,
                    MoviePaths = new List<string> { "/kinofilme-online/", "/" },
                    SeriesPaths = new List<string> { "/serienstream-deutsch/" },
                    SearchPathTemplate = "/?s={query}",
                    AiNotes = "Almanca filmler ve diziler."
                },
                new WebStreamingSiteProfile
                {
                    SiteId = "de_streamcloud",
                    DisplayName = "StreamCloud",
                    BaseUrl = "https://streamcloud.date",
                    MirrorUrls = new List<string> { "https://streamcloud.date", "https://streamcloud.my" },
                    DefaultLanguage = "de",
                    AdapterKey = "de_generic",
                    IsBuiltIn = true,
                    SupportsMovies = true,
                    SupportsSeries = true,
                    MoviePaths = new List<string> { "/", "/kinofilme/", "/filme-stream/" },
                    SeriesPaths = new List<string> { "/serien-stream/" },
                    SearchPathTemplate = "/?do=search&subaction=search&story={query}",
                    AiNotes = "Almanca DLE/sinema yayın akışları."
                },
                new WebStreamingSiteProfile
                {
                    SiteId = "de_hdfilme",
                    DisplayName = "HD-Filme",
                    BaseUrl = "https://hd-filme.today",
                    MirrorUrls = new List<string> { "https://hd-filme.today", "https://hdfilme.my" },
                    DefaultLanguage = "de",
                    AdapterKey = "de_generic",
                    IsBuiltIn = true,
                    SupportsMovies = true,
                    SupportsSeries = true,
                    MoviePaths = new List<string> { "/", "/filme/" },
                    SeriesPaths = new List<string> { "/serien/" },
                    SearchPathTemplate = "/?do=search&subaction=search&story={query}",
                    AiNotes = "Almanca HD sinema ve diziler."
                },
                new WebStreamingSiteProfile
                {
                    SiteId = "de_aniworld",
                    DisplayName = "AniWorld",
                    BaseUrl = "https://aniworld.to",
                    MirrorUrls = new List<string> { "https://aniworld.to" },
                    DefaultLanguage = "de",
                    AdapterKey = "de_serienstream",
                    IsBuiltIn = true,
                    SupportsMovies = false,
                    SupportsSeries = true,
                    SeriesPaths = new List<string> { "/", "/animes", "/neue-episoden" },
                    SearchPathTemplate = "/search?q={query}",
                    AiNotes = "Almanca GerDub/GerSub anime & dizi akışları."
                }
            };
        }

        public static List<WebStreamingSiteProfile> GetAllActiveProfiles()
        {
            var all = new List<WebStreamingSiteProfile>();
            all.AddRange(GetBuiltInTurkishSites());
            all.AddRange(GetBuiltInGermanSites());
            all.AddRange(SmartSiteAnalyzerAi.LoadCustomSites());
            return all;
        }
    }
}
