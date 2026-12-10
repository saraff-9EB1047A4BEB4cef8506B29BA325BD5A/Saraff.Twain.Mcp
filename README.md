# Saraff.Twain.Mcp

MCP-сервер для захвата изображений и коротких видео с TWAIN-устройств.

Поддерживаются три scanner backend'а:

| Платформа | Backend | Как работает |
|---|---|---|
| Windows | `aux` | `Saraff.Twain.Aux` 2.1.1 + отдельный host-процесс, `Saraff.Twain` 1.1.0 |
| Windows | `win32` | `Saraff.Twain` 1.1.0, in-proc, рекомендуемый для камер/DirectX DS |
| Windows/Linux | `twainx` | `Saraff.TwainX` 1.1.0, in-proc |

Камера не является отдельным backend'ом. Она обнаруживается через TWAIN `FileSystem`:
- `twain.FileSystem.IsSupported`;
- `GetEntries()` / `GetCameras()`;
- `CameraPreview` включает запись видео как серию кадров.

Если preview-потока нет, доступен только захват отдельных изображений.

## Структура

```
src/
  Saraff.Twain.Mcp/                 MCP stdio server (net8.0;net8.0-windows)
  Saraff.Twain.Mcp.Core/            модели, image pipeline, output store, FFmpeg
  Saraff.Twain.Mcp.Twain.Aux/       out-of-proc provider (net8.0-windows)
  Saraff.Twain.Mcp.Twain.Win32/     in-proc Windows provider (net8.0-windows)
  Saraff.Twain.Mcp.Twain.TwainX/    in-proc provider (net8.0)
  Saraff.Twain.Mcp.Tool/            launcher for the dotnet tool / MCP server package (net8.0;net10.0)
  Saraff.Twain.Mcp.Host/            Aux host (net48/net8, x86/x64)
tests/
  Saraff.Twain.Mcp.Tests/
scripts/
  build-hosts.ps1
  publish.ps1
```

## Сборка

```powershell
dotnet restore Saraff.Twain.Mcp.slnx
dotnet build Saraff.Twain.Mcp.slnx
dotnet test tests/Saraff.Twain.Mcp.Tests/Saraff.Twain.Mcp.Tests.csproj
```

Host для Aux собирается отдельно для двух битностей и двух runtime:

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\build-hosts.ps1
```

Результат:

```
artifacts/hosts/x86/Saraff.Twain.Mcp.Host.exe        (net8)
artifacts/hosts/x64/Saraff.Twain.Mcp.Host.exe        (net8)
artifacts/hosts-net48/x86/Saraff.Twain.Mcp.Host.exe  (fallback)
artifacts/hosts-net48/x64/Saraff.Twain.Mcp.Host.exe  (fallback)
```

Для DirectX DS нужен **net8 host**: net48 host может отдавать TWAIN callbacks
из другого потока, что для `Saraff.Twain` приводит к `AcquireError` без изображения.
Сервер сначала ищет `hosts`, затем `hosts-net48` (`SARAFF_TWAIN_MCP_HOST_DIR_NET48`).

Публикация:

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\publish.ps1
```

Windows publish кладёт host'ы в `hosts\x86` и `hosts\x64` рядом с сервером.

## Релизы и упаковка

GitHub Actions workflow `.github/workflows/release.yml` запускается по тегам `v*` и
собирает:

- `saraff-twain-mcp-<version>-win-x64.zip` — self-contained Windows-сервер,
  `hosts` и `hosts-net48` для x86/x64;
- `saraff-twain-mcp-<version>-linux-x64.tar.gz` — self-contained Linux-сервер;
- `Saraff.Twain.Mcp.<version>.nupkg` — пакет `.NET tool` с launcher'ом и payload'ами
  для Windows и Linux. Пакет имеет типы `DotnetTool` и `McpServer`, поэтому
  поддерживает установку через `dotnet tool` и запуск через `dnx`, а также
  отображается в каталоге MCP-серверов на NuGet.org.

В релиз также попадают `SHA256SUMS.txt`, `THIRD-PARTY-NOTICES.txt`,
`mcp.json.example` и `README.md`.

Установка dotnet tool:

```powershell
dotnet tool install --global Saraff.Twain.Mcp
saraff-twain-mcp
```

Запуск без установки через `dnx` (нужен .NET 10 SDK):

```powershell
dnx Saraff.Twain.Mcp --yes
```

Версию можно закрепить: `dnx Saraff.Twain.Mcp@0.2.0 --yes`.

Если задан секрет `NUGET_USER`, пакет дополнительно публикуется в
NuGet.org через trusted publishing (`NuGet/login@v1`, environment `nuget`).

## Подключение MCP

```json
{
  "mcpServers": {
    "saraff-twain": {
      "command": "C:\\path\\to\\Saraff.Twain.Mcp.exe",
      "env": {
        "SARAFF_TWAIN_MCP_HOST_DIR": "C:\\path\\to\\hosts",
        "SARAFF_TWAIN_MCP_SCANNER_BACKEND": "auto"
      }
    }
  }
}
```

Linux:

```json
{
  "mcpServers": {
    "saraff-twain": {
      "command": "/opt/saraff-twain/Saraff.Twain.Mcp",
      "env": {
        "SARAFF_TWAIN_MCP_SCANNER_BACKEND": "twainx",
        "SARAFF_TWAINX_DSM_PATH": "/usr/lib/x86_64-linux-gnu/libtwaindsm.so"
      }
    }
  }
}
```

Запуск через `dnx` из NuGet.org (нужен .NET 10 SDK):

```json
{
  "mcpServers": {
    "saraff-twain": {
      "command": "dnx",
      "args": ["Saraff.Twain.Mcp", "--yes"],
      "env": {
        "SARAFF_TWAIN_MCP_SCANNER_BACKEND": "auto"
      }
    }
  }
}
```

## Переменные окружения

| Переменная | Назначение |
|---|---|
| `SARAFF_TWAIN_MCP_SCANNER_BACKEND` | `auto`, `aux`, `win32`, `twainx` |
| `SARAFF_TWAIN_MCP_HOST` | Путь к конкретному Aux host exe |
| `SARAFF_TWAIN_MCP_HOST_DIR` | Каталог с `x86`/`x64` (net8) |
| `SARAFF_TWAIN_MCP_HOST_DIR_NET48` | Fallback-каталог net48 host |
| `SARAFF_TWAIN_MCP_HOST_BITNESS` | `auto`, `x86`, `x64` |
| `SARAFF_TWAIN_DSM_PATH` | Путь к DSM для in-proc `win32` |
| `SARAFF_TWAINX_DSM_PATH` | Путь к `libtwaindsm` на Linux |
| `SARAFF_TWAIN_MCP_OUTPUT_DIR` | Каталог сохранённых capture-файлов |
| `SARAFF_TWAIN_MCP_MAX_INLINE_MB` | Общий лимит исходных байтов inline-изображений в одном ответе, по умолчанию 8 МиБ |
| `SARAFF_TWAIN_MCP_FFMPEG` | Путь к `ffmpeg` для сборки MP4 |

## MCP tools

- `capture_list_devices` — сканеры и камеры, `hasPreview`, `videoSupported`.
- `scanner_scan` — один или несколько листов, PNG/JPEG/TIFF.
- `camera_capture_photo` — один кадр с камеры.
- `camera_record_video` — MP4 из серии preview-кадров; без preview возвращает `camera_preview_not_supported`. Запись требует `saveToDisk=true`; запрос без сохранения отклоняется до включения камеры.
- `capture_get_file` — получить сохранённый файл по ID из ответа захвата. ID действуют до перезапуска сервера и не являются путями на диске. Для ссылки `capture://artifact/<id>` клиент может вызвать MCP `resources/read` (до 32 МиБ исходных данных).
- `capture_doctor` — активный backend, DSM, устройства и предупреждения.

## Текущий объём

Реализовано:
- сканирование через Aux (Windows, x86/x64) и TwainX (in-proc);
- выбор источника, DPI, color mode, feeder, duplex, max pages;
- PNG/JPEG/TIFF, сохранение файлов и `capture_get_file`;
- обнаружение камер через TWAIN `FileSystem`;
- захват still-изображения с камеры;
- запись MP4 из `CameraPreview` при наличии preview;
- `capture_doctor` и выбор backend'а.

Проверено на `Saraff DirectX DS` через backend `win32`:
- список камер, `camera_capture_photo` — кадр 1280x720 PNG;
- `camera_record_video` — серия preview-кадров и MP4 через FFmpeg.

Пока не реализованы отдельные `scanner_get_capabilities` / `scanner_set_capability`: базовые параметры передаются напрямую в `scanner_scan`. Их можно добавить поверх тех же provider'ов без изменения архитектуры.

## Ограничения

- TWAIN требует интерактивной сессии пользователя; служба/Session 0 без impersonation не сможет показать UI драйвера.
- Некоторые драйверы игнорируют `showUi=false`.
- Linux-совместимость зависит от наличия TWAIN 2.x DSM (`libtwaindsm`) и TWAIN data source, обычно SANE-моста.
- `Saraff.TwainX` не поддерживает `SelectSource()` на Linux; источник выбирается через `SetDefaultSource(index)`.
- Запись видео — это серия кадров из `CameraPreview`; реальный FPS зависит от драйвера.
- На Windows с DirectX DS используйте `win32` или `aux` 2.1.1 с net8 host. Для Aux через MCP проверены фото из preview и запись MP4 с чтением через `resources/read`. `Saraff.TwainX` выдаёт ошибку потока при camera callback этого DS.
- `capture_list_devices` с `backend=auto` объединяет устройства всех доступных провайдеров; для камер выбирайте ID с `:win32:`.
- MP4 собирается через внешний FFmpeg. Без FFmpeg возвращается ошибка кодирования.
- Изображения декодируются/кодируются через `SixLabors.ImageSharp` 2.1.13 (Apache-2.0). NuGet сообщает известные advisories для этой ветки; входные данные — локальные изображения сканера/камеры. При переходе на ImageSharp 3/4 требуется коммерческая лицензия Six Labors.
- `Saraff.Twain`, `Saraff.TwainX`, `Saraff.Twain.Aux` распространяются по LGPL-3.0-or-later.
