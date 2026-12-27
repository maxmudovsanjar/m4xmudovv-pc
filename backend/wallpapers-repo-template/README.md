# m4xmudovv-wallpapers (template)

Bu papka alohida `mahmudovsanjar001-lang/m4xmudovv-wallpapers` reposi uchun tayyor workflow shablonidir.
Asosiy Python kodi `m4xmudovv` reposidagi `backend/workshop_backend/release_sync.py` dan qayta ishlatiladi — kod ikki marta yozilmaydi.

## Qanday ishlaydi
1. Har 4 soatda (yoki **Actions → Sync Telegram Wallpapers → Run workflow** orqali qo‘lda) ishlaydi.
2. Telegram bot orqali (`TG_BOT_TOKEN`, `TG_API_ID`, `TG_API_HASH` — faqat GitHub Secrets) `t.me/m4xmudovvv` kanalidan xabarlarni message ID bo‘yicha o‘qiydi.
3. Yangi video/rasmlarni yuklab, FFmpeg bilan 640px WebP thumbnail (qora kadrlardan qochib) tayyorlaydi, resolution/duration/size/SHA-256 ni hisoblaydi.
4. Fayllarni `m4xmudovv-wallpapers` reposining GitHub Release assetlariga yuklaydi (1000 limitdan oldin, 900 da avtomatik yangi release ochadi).
5. `catalog.json` va `sync_state.json` fayllarini yangilab repoga commit qiladi.

## Ommaviy `catalog.json` URL
```
https://raw.githubusercontent.com/mahmudovsanjar001-lang/m4xmudovv-wallpapers/main/catalog.json
```

> Eslatma: Hech qachon `TG_BOT_TOKEN`, `TG_API_ID`, `TG_API_HASH` qiymatlarini kodga, logga yoki desktop ilovaga yozmang.
