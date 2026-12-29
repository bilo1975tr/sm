import { VERSION, PORT } from '../config/constants.js';

export const SYSTEM_PLUGINS = [
  {
    id: 'local_network_server',
    name: 'Yerel Ağ Medya Sunucusu',
    category: 'Sunucu & Ağ',
    version: VERSION,
    author: 'StreamMesh',
    icon: '📡',
    description: 'Web Portalı, M3U yayın listesi dağıtımı ve CORS ayarlarını yönetir.',
    isEnabled: true,
    status: 'Aktif',
    statusMessage: 'Sunucu aktif ve bağlantıları karşılıyor.',
    stats: {
      Port: String(PORT),
      Durum: 'Çevrimiçi'
    },
    settings: [
      {
        key: 'EnableCors',
        label: 'CORS Başlıklarını Etkinleştir',
        description: 'Tarayıcı tabanlı HLS oynatıcıların akışlara erişmesine izin verir.',
        type: 'boolean',
        value: 'true',
        defaultValue: 'true'
      }
    ]
  },
  {
    id: 'p2p_stats',
    name: 'AceStream P2P Motoru',
    category: 'Yayın Motoru',
    version: '1.2.0',
    author: 'StreamMesh',
    icon: '⚡',
    description: 'acestream:// hash yayınlarını yerel AceStream Engine üzerinden HLS/HTTP akışına dönüştürür.',
    isEnabled: true,
    status: 'Aktif',
    statusMessage: 'P2P akış yönlendiricisi hazır.',
    stats: {
      'Motor Portu': '6878',
      'Motor Durumu': 'Hazır'
    },
    settings: [
      {
        key: 'AcePort',
        label: 'AceStream Engine HTTP Portu',
        description: 'Yerel AceStream motorunun dinlediği port (varsayılan: 6878).',
        type: 'number',
        value: '6878',
        defaultValue: '6878'
      }
    ]
  },
  {
    id: 'epg_guide',
    name: 'Canlı Yayın Rehberi (EPG)',
    category: 'İçerik & Rehber',
    version: '1.1.0',
    author: 'StreamMesh',
    icon: '📅',
    description: 'Canlı TV kanalları için anlık ve sıradaki program akışı bilgilerini sunar.',
    isEnabled: true,
    status: 'Aktif',
    statusMessage: 'EPG rehber servisi çalışıyor.',
    stats: {
      'Eşleşen Kanal': '—'
    },
    settings: [
      {
        key: 'ShowNextProgram',
        label: 'Sıradaki Programı Göster',
        description: 'Rehber kartlarında bir sonraki yayın bilgisini gösterir.',
        type: 'boolean',
        value: 'true',
        defaultValue: 'true'
      }
    ]
  },
  {
    id: 'metadata_enricher',
    name: 'Akıllı Meta Veri Zenginleştirici',
    category: 'İçerik & Rehber',
    version: '1.0.5',
    author: 'StreamMesh',
    icon: '🎬',
    description: 'Dizi ve filmler için ücretsiz genel kaynaklardan afiş ve açıklama verilerini doğrular.',
    isEnabled: true,
    status: 'Aktif',
    statusMessage: 'Meta veri bağlantısı hazır.',
    stats: {
      Kaynak: 'TVMaze / Açık API'
    },
    settings: []
  },
  {
    id: 'xtream_client',
    name: 'Gelişmiş Akış Proxy İstemcisi',
    category: 'Sunucu & Ağ',
    version: '1.3.0',
    author: 'StreamMesh',
    icon: '🌐',
    description: 'Özel User-Agent başlığı ve HLS manifest yeniden yazımı ile dış yayınları aktarır.',
    isEnabled: true,
    status: 'Aktif',
    statusMessage: 'Proxy aktarıcısı etkin.',
    stats: {
      Mod: 'DNS-Pinned Proxy'
    },
    settings: [
      {
        key: 'UserAgentOverride',
        label: 'Özel User-Agent',
        description: 'Dış yayın sunucularına gönderilecek User-Agent başlığı (boş bırakılırsa varsayılan kullanılır).',
        type: 'text',
        value: '',
        defaultValue: ''
      }
    ]
  },
  {
    id: 'auto_updater',
    name: 'Otomatik Güncelleme Denetleyicisi',
    category: 'Sistem',
    version: VERSION,
    author: 'StreamMesh',
    icon: '🔄',
    description: 'Uygulama ve web portalı sürüm uyumluluğunu takip eder.',
    isEnabled: true,
    status: 'Aktif',
    statusMessage: 'Sürüm takibi etkin.',
    stats: {
      'Son Denetlenen Sürüm': `v${VERSION}`
    },
    settings: []
  },
  {
    id: 'system_maintenance',
    name: 'Bakım ve Yapılandırma Yöneticisi',
    category: 'Sistem',
    version: '1.0.0',
    author: 'StreamMesh',
    icon: '🛠️',
    description: 'Eklenti yapılandırmalarının diske güvenli biçimde kaydedilmesini ve doğrulanmasını sağlar.',
    isEnabled: true,
    status: 'Aktif',
    statusMessage: 'Yapılandırma senkronizasyonu hazır.',
    stats: {
      Depolama: 'data/pluginsState.json'
    },
    settings: []
  },
  {
    id: 'user_auth',
    name: 'Kullanıcı Kimlik Doğrulama & Ebeveyn Kontrolü',
    category: 'Sistem',
    version: '1.2.0',
    author: 'StreamMesh',
    icon: '🛡️',
    description: 'Kilitli kanallar için 4 haneli ebeveyn güvenlik PIN kodu korumasını ve aktif profili yönetir.',
    isEnabled: true,
    status: 'Aktif',
    statusMessage: 'Ebeveyn kontrolü ve profil ayarları hazır.',
    stats: {
      'PIN Koruması': 'Yapılandırılabilir'
    },
    settings: [
      {
        key: 'EnableParentalPin',
        label: 'Ebeveyn Koruması / PIN Kodu',
        description: 'Yetişkin veya kilitli kategorileri şifre ile korur.',
        type: 'boolean',
        value: 'true',
        defaultValue: 'true'
      },
      {
        key: 'ParentalPin',
        label: 'Ebeveyn Güvenlik PIN Kodu',
        description: 'Kısıtlı içerikler için 4 haneli güvenlik PIN kodu (isteğe bağlı).',
        type: 'password',
        value: '',
        defaultValue: ''
      },
      {
        key: 'CurrentProfileName',
        label: 'Aktif Profil',
        description: 'İzleme geçmişi ve favorilerin kaydedildiği profil adı.',
        type: 'text',
        value: 'Varsayılan Kullanıcı',
        defaultValue: 'Varsayılan Kullanıcı'
      }
    ]
  }
];
