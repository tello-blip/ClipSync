# ClipSync: appunti da Windows e Linux ad Android

Copi qualcosa sul PC (testo, oppure uno screenshot con `Win+Shift+S` / `Stamp` / Spectacle) e lo ritrovi subito negli appunti del telefono.

- **Cifrato**: ogni messaggio è cifrato e autenticato con AES-256-GCM. La chiave viene creata sul PC e passata al telefono durante l'associazione.
- **Nessuna porta aperta sul PC**: via Wi-Fi è il PC a collegarsi al telefono (connessione in uscita), quindi il firewall del PC non va toccato. Il telefono resta in ascolto sulla porta 8765 e accetta solo chi ha la chiave.
- **Wi-Fi o Bluetooth**: si usa il Wi-Fi quando il PC raggiunge il telefono. Altrimenti, dopo circa 20 secondi, il telefono si collega al PC via Bluetooth. Appena il PC lo raggiunge di nuovo via Wi-Fi, il Bluetooth viene chiuso.

## File pronti

- `dist/ClipSync.exe`: app per Windows, resta nell'area di notifica (serve il .NET 9 Desktop Runtime).
- `dist/linux/clipsync`: app per Linux (Fedora KDE), eseguibile nativo che non richiede .NET.
- `dist/ClipSync.apk`: app per Android 8 o superiore.

## Installazione

1. **PC Windows**: avvia `dist/ClipSync.exe`. Compare un'icona nell'area di notifica vicino all'orologio: grigia se nessun telefono è connesso, verde se è connesso, arancione se è in pausa.
   - Dal menu dell'icona: *Avvia con Windows*.
   **PC Fedora KDE**: installa i requisiti e poi l'app, solo per il tuo utente. Lo script copia `dist/linux/clipsync` e non usa .NET; se il file manca, vedi *Compilare*. Avviala dal menu delle applicazioni: l'icona è la stessa.
   ```bash
   sudo dnf install wl-clipboard kdialog
   ./pc/ClipSync.Linux/install.sh
   ```
   - Dal menu dell'icona: *Avvia all'accesso*. Per rimuovere l'app: `install.sh --uninstall`.
2. **Telefono**: installa l'APK (`adb install dist\ClipSync.apk`, oppure copialo sul telefono e aprilo).
   - Concedi i permessi *Notifiche* e *Dispositivi nelle vicinanze*.
   - Premi **Non ottimizzare la batteria**, altrimenti Android chiude la connessione a schermo spento.

## Associazione

**Via Bluetooth (consigliata)**
1. Accoppia il telefono con il PC nelle impostazioni Bluetooth, come per qualsiasi altro dispositivo.
2. Nell'app: **Associa via Bluetooth…** e scegli il PC.
3. Sul PC compare "Associare il telefono …?". Premi **Sì** (su Linux **Associa**).

Il PC manda la chiave sul collegamento Bluetooth, che è già cifrato dal sistema. A ogni connessione il telefono comunica al PC il suo indirizzo Wi-Fi, così il PC può collegarsi a lui.

**Con codice (solo Wi-Fi)**: dall'icona del PC apri *Codice di associazione manuale…* e scrivi il codice nell'app. Il PC trova il telefono da solo: se non conosce il suo indirizzo, prova ogni 2 minuti gli indirizzi della rete locale sulla porta 8765.

## Uso

- Su Android il testo si incolla normalmente.
- Le immagini compaiono negli appunti della tastiera (Gboard, tastiera Samsung) e si incollano nelle app che accettano immagini (WhatsApp, Telegram, Gmail…).
- I contenuti marcati come "da non sincronizzare" (ad esempio dai password manager) non vengono inviati.
- **Pausa**: dal menu dell'icona del PC.
- **Nuova chiave**: dal menu del PC. Scollega tutti i telefoni, che vanno poi associati di nuovo (utile se perdi il telefono).

## Requisiti

- **PC**: Windows 10 versione 2004 o successiva, oppure Windows 11, con il .NET 9 Desktop Runtime (oppure la versione autonoma, vedi *Compilare*). Il Bluetooth è facoltativo.
  - **Linux**: Fedora KDE con Plasma 6 su Wayland, `wl-clipboard` e `kdialog`. Non serve .NET. Altre distribuzioni con Plasma 6 dovrebbero funzionare, ma non sono state provate.
- **Telefono o tablet**: Android 8.0 o successivo. Wi-Fi e Bluetooth sono facoltativi, ma ne serve almeno uno.
- PC e telefono devono avere la stessa versione di ClipSync: la 1.1 non si collega alla 1.0.

## Sicurezza

- Al primo avvio il PC crea una chiave casuale a 256 bit, protetta con DPAPI. Su Linux la chiave è in un file leggibile solo dal tuo utente (permessi 600, come le chiavi SSH), non cifrato: se il portatile può essere rubato, usa la cifratura del disco. Sul telefono la chiave è cifrata con una chiave dell'Android Keystore, che non esce dal dispositivo.
- Ogni connessione inizia con una sfida: entrambe le parti mandano un numero casuale e ne ricavano una chiave di sessione (HMAC-SHA256). Il traffico registrato non si può quindi riusare, e chi non ha la chiave non va oltre il primo messaggio.
- Tutti i messaggi sono cifrati e autenticati con AES-256-GCM, sia via Wi-Fi sia via Bluetooth.
- Prima che l'altra parte abbia dimostrato di avere la chiave, si accettano solo messaggi piccoli (1 KB). Il telefono gestisce al massimo 8 connessioni non ancora verificate alla volta.
- L'associazione Bluetooth richiede un accoppiamento autenticato del sistema e una conferma sul PC. Il PC mostra una sola richiesta di associazione alla volta.
- I dati dell'app Android sono esclusi da backup e trasferimenti su un nuovo dispositivo.

## Affidabilità

- **PC**: gli errori imprevisti vengono scritti nel log e l'app continua a funzionare. Se il Bluetooth non è disponibile (adattatore spento, driver non pronto) riprova ogni minuto. Dopo lo standby si ricollega subito.
- **Telefono**: il servizio riparte da solo dopo un errore, dopo il riavvio del telefono e dopo un aggiornamento dell'app. I testi molto lunghi (oltre 200 KB) passano come file, perché gli appunti di Android hanno un limite di circa 1 MB.
- **Connessione**: se il Wi-Fi cade, entro circa 20 secondi si passa al Bluetooth. Le connessioni morte si riconoscono in circa 100 secondi.

## Limiti

- Funziona solo dal PC ad Android: Android non permette alle app di leggere gli appunti in background.
- Via Bluetooth uno screenshot grande impiega qualche secondo.
- Testo e immagini fino a 20 MB.
- Su Linux le immagini si inviano solo se il programma le offre in PNG. I file copiati da Dolphin non vengono inviati.
- Le reti Wi-Fi con "isolamento dei client" (molte reti ospiti o aziendali) bloccano il collegamento diretto: in quel caso ClipSync usa il Bluetooth.

## Problemi

- Log del PC: `%APPDATA%\ClipSync\log.txt`
- Chiave del PC: `%APPDATA%\ClipSync\key` (protetta con DPAPI, leggibile solo dal tuo utente Windows).
- Indirizzi Wi-Fi dei telefoni noti al PC: `%APPDATA%\ClipSync\phones.txt`.
- Su Linux gli stessi file sono in `~/.config/ClipSync/`. La chiave non è cifrata, ma solo il tuo utente può leggerla.
- **"Appunti non leggibili" nel menu su Linux**: manca il pacchetto `wl-clipboard`.
- Stato sul telefono: nella notifica fissa e nella schermata dell'app.
- **Il telefono si scollega a schermo spento**: alcuni produttori (Samsung, Xiaomi, Huawei, OnePlus…) chiudono le app in background. Oltre a *Non ottimizzare la batteria*, segui le istruzioni per il tuo modello su https://dontkillmyapp.com.
- **Xiaomi / MIUI / HyperOS**: nelle autorizzazioni dell'app consenti anche l'accesso agli *Appunti*.
- **Dopo "Nuova chiave" sul PC**: sul telefono compare "Rifiutato dal PC". Associalo di nuovo.

## Compilare

```powershell
# PC, richiede il .NET 9 Desktop Runtime sul computer di destinazione
dotnet publish pc\ClipSync\ClipSync.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o dist

# PC, versione autonoma (più grande, non richiede .NET); usa win-arm64 per i PC ARM
dotnet publish pc\ClipSync\ClipSync.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -o dist\standalone

# Android (JDK di Android Studio)
$env:JAVA_HOME = "C:\Program Files\Android\Android Studio\jbr"
cd android; .\gradlew.bat testDebugUnitTest assembleDebug
```

**PC Linux**: `./pc/ClipSync.Linux/build.sh` crea `dist/linux/clipsync` (servono `gcc`, `curl` e `zlib-ng-compat-devel`). Il compilatore .NET viene scaricato in `.toolchain/`, dentro il progetto e fuori da git: non viene installato nel sistema. Finita la compilazione puoi cancellare la cartella.

### APK firmato per la pubblicazione

L'APK di debug va bene solo per le prove. Per distribuirlo:

1. Crea una chiave, una volta sola, e conservala **fuori dal repository** (se la perdi non puoi più aggiornare l'app):
   `keytool -genkeypair -v -keystore C:\chiavi\clipsync.jks -alias clipsync -keyalg RSA -keysize 4096 -validity 10000`
2. Crea `android/keystore.properties` (è escluso da git):
   ```
   storeFile=C:/chiavi/clipsync.jks
   storePassword=...
   keyAlias=clipsync
   keyPassword=...
   ```
3. `.\gradlew.bat assembleRelease` crea `android/app/build/outputs/apk/release/app-release.apk`.

## Struttura

```
pc/ClipSync.Core/   parte comune a Windows e Linux (C#, nessuna dipendenza dal sistema operativo)
  Protocol.cs       formato dei messaggi + AES-GCM
  Hub.cs            telefoni connessi, invio, associazione
  WifiConnector.cs  connessione Wi-Fi in uscita verso il telefono
  KeyStore.cs       chiave, codice manuale, indirizzi dei telefoni
  Log.cs            log su file
pc/ClipSync/        app Windows (WinForms, nessun pacchetto esterno)
  BluetoothServer.cs   server Bluetooth RFCOMM (WinRT)
  ClipboardWatcher.cs  lettura degli appunti
  DpapiProtector.cs    protezione della chiave con DPAPI
  Program.cs        icona nell'area di notifica e menu
pc/ClipSync.Linux/  app Linux per KDE Plasma (unico pacchetto esterno: Tmds.DBus.Protocol)
  BluetoothServer.cs   server Bluetooth RFCOMM (BlueZ, via D-Bus)
  ClipboardWatcher.cs  lettura degli appunti Wayland (wl-paste)
  Tray.cs           icona e menu nel vassoio di Plasma (StatusNotifierItem)
  Desktop.cs        finestre kdialog, avvio all'accesso, file della chiave
  Program.cs        avvio e collegamento delle parti
  build.sh          compila, con il compilatore in .toolchain/
  install.sh        copia l'app in ~/.local
android/            app Android (Kotlin, solo androidx.core)
  Protocol.kt       stesso formato del PC
  Config.kt         impostazioni, chiave protetta dall'Android Keystore
  ClipService.kt    servizio in primo piano: ascolto Wi-Fi :8765, Bluetooth di riserva, scrittura degli appunti
  MainActivity.kt   schermata: associazione, avvio/arresto
  ProtocolTest.kt   test: cifratura, sfida, limiti, compatibilità con l'app del PC
```

## Licenza

GPL-3.0, vedi [LICENSE](LICENSE).
