# StreamMesh

Yerel ağ medya sunucusu, akıllı yayın yönlendiricisi ve Web TV portalı.

## Özellikler

- **Web Portal & TV Modu**: Canlı TV, VOD Film, Dizi, Devam Et, Favoriler, TV Rehberi (EPG) ve TV Kumanda/Klavye D-Pad gezinmesi.
- **Akıllı Yayın Proxy & M3U Dağıtımı**: HLS (`.m3u8`) manifest yeniden yazımı, çoklu kaynak yönlendirmesi, AceStream P2P aktarım desteği ve `/playlist.m3u` dışa aktarımı.
- **Windows Masaüstü Uygulaması (.NET 10 LTS / WPF)**: `libmpv` tabanlı yüksek performanslı oynatma, SQLite (WAL) kütüphane yönetimi, EPG ve eklenti merkezi.

## Web Sunucusunu Yerel Olarak Çalıştırma

**Gereksinim:** Node.js 20+

```bash
npm install
npm run dev
```

Sunucu varsayılan olarak `http://localhost:3000` adresinde başlar (`PORT` ortam değişkeni ile özelleştirilebilir).

