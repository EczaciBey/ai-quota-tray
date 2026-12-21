# AI Quota — Kurulum ve Oturum Açma Rehberi

Claude, Gemini (Antigravity) ve Codex CLI kalan kullanımlarınızı Windows görev çubuğundan canlı takip eden hafif masaüstü aracıdır.

## 1. Kurulum

1. `AIQuota-Setup.exe` dosyasını çalıştırın ve **Kur ve Başlat** butonuna basın.
2. Kurulum tamamlandığında program otomatik olarak başlar ve görev çubuğunda görünür.
3. Programı kaldırmak için Windows **Ayarlar → Uygulamalar → AI Quota → Kaldır** yolunu kullanabilirsiniz.

---

## 2. Oturum Açma ve CLI Kurulumu

Program ilk kez açıldığında kayıtlı oturum bulamazsa **Oturum & CLI Kurulumu** penceresini otomatik açar (daha sonra şeride sağ tıklayıp **Oturum & CLI Kurulumu...** ile de açabilirsiniz).

### Otomatik (Tek Tıkla)
Kurulum penceresindeki ilgili sağlayıcı butonuna (**CLI Kur + Giriş** / **Giriş Yap**) tıklayın:
- **Node.js / npm** yoksa otomatik olarak `winget` ile kurar.
- **Claude** veya **Codex** CLI kurulu değilse otomatik indirir ve tarayıcıdan giriş ekranını açar.

### Manuel Komutlar (PowerShell)

#### A) Claude Code (`~/.claude/.credentials.json`)
```powershell
# CLI yoksa kur:
npm install -g @anthropic-ai/claude-code

# Oturum aç (tarayıcı açılır; açılmazsa /login yazın):
claude
```

#### B) Gemini / Antigravity (`gemini:antigravity`)
Antigravity masaüstü uygulamasından bağımsız olarak `agy` CLI oturumu gerekir:
```powershell
# agy CLI yoksa kur:
winget install -e --id Google.AntigravityCLI

# Google hesabıyla oturum aç:
agy login
```

#### C) Codex CLI (`~/.codex/auth.json`)
```powershell
# CLI yoksa kur:
npm install -g @openai/codex

# Oturum aç (tarayıcı açılır):
codex login

# Farklı bir hesaba geçmek için:
codex logout; codex login
```

---

## 3. Kullanım İpuçları
- **Sürükle:** Görev çubuğundaki şeridi sol tıkla tutup sağa/sola taşıyabilirsiniz.
- **Detay Kartı:** Şeride tek tıkla 5 saatlik ve haftalık limitleri, sıfırlanma sürelerini görün.
- **AG Claude:** Gemini kartının sağ üstündeki **`▸`** okuna tıklayarak Antigravity içindeki Claude havuzunu açabilirsiniz.
- **Otomatik Başlatma:** Şeride sağ tıklayıp **Windows ile Başlat** seçeneğini açıp kapatabilirsiniz.
