# Translating WinPDF

WinPDF keeps side-by-side translation files in the [`translations/`](translations/) folder so anyone can compare strings with English and fix AI-generated or outdated translations directly in GitHub's web editor—no XML editing or local toolchain required.

## Language status

| Code | Language | Status | File |
|------|----------|--------|------|
| `en-US` | English | Source / Ready | [`src/WinPDF/Strings/en-US/Resources.resw`](src/WinPDF/Strings/en-US/Resources.resw) |
| `pt-BR` | Português (Brasil) | Ready | [`translations/pt-BR.json`](translations/pt-BR.json) |
| `de-DE` | Deutsch | Beta (AI-translated, awaiting review) | [`translations/de-DE.json`](translations/de-DE.json) |
| `es-ES` | Español (España) | Beta (AI-translated, awaiting review) | [`translations/es-ES.json`](translations/es-ES.json) |
| `es-419` | Español (Latinoamérica) | Beta (AI-translated, awaiting review) | [`translations/es-419.json`](translations/es-419.json) |
| `fr-FR` | Français | Beta (AI-translated, awaiting review) | [`translations/fr-FR.json`](translations/fr-FR.json) |
| `it-IT` | Italiano | Beta (AI-translated, awaiting review) | [`translations/it-IT.json`](translations/it-IT.json) |
| `nl-NL` | Nederlands | Beta (AI-translated, awaiting review) | [`translations/nl-NL.json`](translations/nl-NL.json) |
| `pl-PL` | Polski | Beta (AI-translated, awaiting review) | [`translations/pl-PL.json`](translations/pl-PL.json) |
| `tr-TR` | Türkçe | Beta (AI-translated, awaiting review) | [`translations/tr-TR.json`](translations/tr-TR.json) |
| `ru-RU` | Русский | Beta (AI-translated, awaiting review) | [`translations/ru-RU.json`](translations/ru-RU.json) |
| `uk-UA` | Українська | Beta (AI-translated, awaiting review) | [`translations/uk-UA.json`](translations/uk-UA.json) |
| `zh-CN` | 中文 (简体) | Beta (AI-translated, awaiting review) | [`translations/zh-CN.json`](translations/zh-CN.json) |
| `zh-TW` | 中文 (繁體) | Beta (AI-translated, awaiting review) | [`translations/zh-TW.json`](translations/zh-TW.json) |
| `ja-JP` | 日本語 | Beta (AI-translated, awaiting review) | [`translations/ja-JP.json`](translations/ja-JP.json) |
| `ko-KR` | 한국어 | Beta (AI-translated, awaiting review) | [`translations/ko-KR.json`](translations/ko-KR.json) |

> **Tip:** In Alpha/Beta builds of WinPDF, you can preview Beta languages under **Settings → Advanced → Enable AI translations (Beta)**.

## How to fix or improve a translation (GitHub Web)

1. Open the file for your language in [`translations/`](translations/) (for example, [`translations/es-ES.json`](translations/es-ES.json)).
2. Click the **Edit (pencil)** icon on GitHub.
3. Each entry shows the English source (`"en"`) right above the translation (`"value"`):
   ```json
   "Dialog_SendEmail_Title": {
     "en": "Send email?",
     "value": "¿Enviar correo electrónico?"
   }
   ```
4. Edit **only** the `"value"` string:
   - Keep placeholders such as `{0}`, `{1}`, or `{0:0.#}` **exactly** as they appear in `"en"`.
   - Keep `\n` line breaks where `"en"` has them.
   - Keep keyboard shortcuts (`Ctrl+S`, `F11`, `Esc`) accurate for the target language.
5. Open a Pull Request. A maintainer (or CI check) will sync the corresponding `.resw` file if you edited only the JSON on GitHub.

## Syncing and validating locally (optional)

If you have PowerShell 7+ (`pwsh`) and a local clone:

```powershell
# Apply edits from translations/<lang>.json into src/WinPDF/Strings/<lang>/Resources.resw
pwsh .\tools\Sync-Translations.ps1 -Mode Import

# Refresh translations/<lang>.json with any new en-US keys
pwsh .\tools\Sync-Translations.ps1 -Mode Export

# Validate key parity, {0}/{1} placeholders, and JSON <-> .resw sync
pwsh .\tools\Check-Resources.ps1
```

## Contribution Licensing

By submitting a translation Pull Request, you confirm it is your original work and agree to license it under both the repository's **GNU GPLv3** license and **MIT / CC0-1.0** so the maintainer may include it in current and future editions or distributions of WinPDF.
