# AWYKEN

AWYKEN is a .NET MAUI Android app with a shared Blazor UI and an `AWYKEN.Web` API. The mobile app talks to the API over HTTPS; database credentials belong on the server and must never be included in the mobile app.

## Requirements

- .NET 10 SDK
- Android SDK and Android build tools, installed through Visual Studio with the .NET MAUI workload or with `dotnet workload install maui-android`
- An Android device or emulator (Android 7.0 / API 24 or later)
- A deployed `AWYKEN.Web` API endpoint using HTTPS for a working app

## Set up the API

1. Deploy `AWYKEN.Web` to an HTTPS host.
2. Configure `AWYKEN_API_TOKEN_SECRET` on the server with a random secret of at least 32 bytes.
3. Configure the server's Azure SQL settings. Prefer managed identity where available, and restrict database networking to the API host.
4. Set `AWYKEN/Resources/Raw/api-base-url.txt` to the public HTTPS origin of the deployed API, including a trailing slash, for example:

   ```text
   https://awyken.example.edu/
   ```

   This URL is public app configuration. Do not put SQL credentials, the API signing secret, or administrator passwords in this file or any mobile build setting. See [docs/mobile-api-security.md](docs/mobile-api-security.md) for server and credential guidance.

## Build a release APK

Run these commands from the repository root:

```powershell
dotnet workload install maui-android
dotnet restore AWYKEN/AWYKEN.csproj
dotnet publish AWYKEN/AWYKEN.csproj -f net10.0-android -r android-arm64 -c Release -p:AndroidPackageFormats=apk -p:PublishTrimmed=false -p:RunAOTCompilation=false
```

The installable ARM64 APK is `AWYKEN/bin/Release/net10.0-android/android-arm64/publish/com.companyname.awyken-Signed.apk`. Copy it to an Android device and open it, or install it with Android Debug Bridge:

```powershell
adb install -r "AWYKEN/bin/Release/net10.0-android/android-arm64/publish/com.companyname.awyken-Signed.apk"
```

The default Release APK is suitable for local installation and testing. For distribution through an app store or to users, configure a private Android signing key and sign the package with that key; never commit the keystore or its passwords.

## Run the web API locally

The Android app needs an HTTPS API URL that the device can reach. Configure the API's database settings and token secret first, then run the web project:

```powershell
dotnet run --project AWYKEN.Web/AWYKEN.Web.csproj
```

For an Android emulator, use a reachable HTTPS development endpoint or a hosted HTTPS instance in `api-base-url.txt`; `localhost` on the emulator refers to the emulator itself, not the development computer. Do not disable HTTPS certificate validation for production builds.

## Repository layout

- `AWYKEN/` — .NET MAUI mobile app
- `AWYKEN.Shared/` — shared UI, services, and data contracts
- `AWYKEN.Web/` — ASP.NET Core API and web host
- `AWYKEN.OcrWorker/` — OCR worker project
- `docs/mobile-api-security.md` — API and database security details
