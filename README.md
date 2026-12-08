# ClipSync: appunti da Windows ad Android

Copi qualcosa sul PC (testo, oppure uno screenshot con `Win+Shift+S` / `Stamp`) e lo ritrovi subito negli appunti del telefono.

- **Cifrato**: ogni messaggio è cifrato e autenticato con AES-256-GCM. La chiave viene creata sul PC e passata al telefono durante l'associazione.
- **Nessuna porta aperta sul PC**: via Wi-Fi è il PC a collegarsi al telefono (connessione in uscita), quindi il firewall di Windows non va toccato. Il telefono resta in ascolto sulla porta 8765 e accetta solo chi ha la chiave.
- **Wi-Fi o Bluetooth**: si usa il Wi-Fi quando il PC raggiunge il telefono. Altrimenti, dopo circa 20 secondi, il telefono si collega al PC via Bluetooth. Appena il PC lo raggiunge di nuovo via Wi-Fi, il Bluetooth viene chiuso.

## File pronti

- `dist/ClipSync.exe`: app per Windows, resta nell'area di notifica (serve il .NET 9 Desktop Runtime).
- `dist/ClipSync.apk`: app per Android 8 o superiore.

## Installazione

1. **PC**: avvia `dist/ClipSync.exe`. Compare un'icona nell'area di notifica vicino all'orologio: grigia se nessun telefono è connesso, verde se è connesso, arancione se è in pausa.
   - Dal menu dell'icona: *Avvia con Windows*.
2. **Telefono**: installa l'APK (`adb install dist\ClipSync.apk`, oppure copialo sul telefono e aprilo).
   - Concedi i permessi *Notifiche* e *Dispositivi nelle vicinanze*.
   - Premi **Non ottimizzare la batteria**, altrimenti Android chiude la connessione a schermo spento.

## Associazione

**Via Bluetooth (consigliata)**
1. Accoppia il telefono con il PC nelle impostazioni Bluetooth, come per qualsiasi altro dispositivo.
2. Nell'app: **Associa via Bluetooth…** e scegli il PC.
3. Sul PC compare "Associare il telefono …?". Premi **Sì**.

Il PC manda la chiave sul collegamento Bluetooth, che è già cifrato dal sistema. A ogni connessione il telefono comunica al PC il suo indirizzo Wi-Fi, così il PC può collegarsi a lui.

**Con codice (solo Wi-Fi)**: dall'icona del PC apri *Codice di associazione manuale…* e scrivi il codice nell'app. Il PC trova il telefono da solo: se non conosce il suo indirizzo, prova ogni 2 minuti gli indirizzi della rete locale sulla porta 8765.

## Uso

- Su Android il testo si incolla normalmente.
- Le immagini compaiono negli appunti della tastiera (Gboard, tastiera Samsung) e si incollano nelle app che accettano immagini (WhatsApp, Telegram, Gmail…).
- I contenuti marcati come "da non sincronizzare" (ad esempio dai password manager) non vengono inviati.
- **Pausa**: dal menu dell'icona del PC.
- **Nuova chiave**: dal menu del PC. Scollega tutti i telefoni, che vanno poi associati di nuovo (utile se perdi il telefono).

## Limiti

- Funziona solo da Windows ad Android: Android non permette alle app di leggere gli appunti in background.
- Via Bluetooth uno screenshot grande impiega qualche secondo.
- Testo e immagini fino a 20 MB.

## Problemi

- Log del PC: `%APPDATA%\ClipSync\log.txt`
- Chiave del PC: `%APPDATA%\ClipSync\key` (protetta con DPAPI, leggibile solo dal tuo utente Windows).
- Indirizzi Wi-Fi dei telefoni noti al PC: `%APPDATA%\ClipSync\phones.txt`.
- Stato sul telefono: nella notifica fissa e nella schermata dell'app.

## Compilare

```powershell
# PC
dotnet publish pc\ClipSync\ClipSync.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o dist

# Android (JDK di Android Studio)
$env:JAVA_HOME = "C:\Program Files\Android\Android Studio\jbr"
cd android; .\gradlew.bat assembleDebug
```

## Struttura

```
pc/ClipSync/        app Windows (C#, WinForms, nessun pacchetto esterno)
  Protocol.cs       formato dei messaggi + AES-GCM
  Hub.cs            telefoni connessi, invio, associazione
  Servers.cs        connessione Wi-Fi in uscita verso il telefono e server Bluetooth RFCOMM
  ClipboardWatcher.cs  lettura degli appunti
  KeyStore.cs       chiave (DPAPI), codice manuale, indirizzi dei telefoni
  Program.cs        icona nell'area di notifica e menu
android/            app Android (Kotlin, solo androidx.core)
  Protocol.kt       stesso formato del PC
  Config.kt         impostazioni, chiave protetta dall'Android Keystore
  ClipService.kt    servizio in primo piano: ascolto Wi-Fi :8765, Bluetooth di riserva, scrittura degli appunti
  MainActivity.kt   schermata: associazione, avvio/arresto
```

## Licenza

GPL-3.0, vedi [LICENSE](LICENSE).
