# DeckPulse

Независимый плагин для FIFINE Control Deck (StreamDock SDK), Windows. Версия 0.2.0.

Динамические кнопки C:, E:, F:, G:, H: показывают заполнение тома и свободное место в ГиБ (формат Windows GB). Уровни: зелёный до 80%, янтарный 80–89%, красный от 90%. Недоступные тома явно обозначаются. Нажатие открывает корень соответствующего доступного диска в Проводнике. Обновление каждые четыре секунды только для видимых кнопок; чтение локальных метаданных томов, без сетевых запросов и изменений файлов на контролируемых томах.

Сборка: `dotnet restore --configfile NuGet.Config -p:NuGetAudit=false`, `dotnet publish -c Release --no-restore --self-contained false -o publish`. Требуется .NET Desktop Runtime 10. Установка: пакет .sdPlugin в пользовательский каталог HotSpot/StreamDock/plugins.

Протокол: [StreamDock Plugin SDK](https://sdk.key123.vip/en/guide/architecture.html).

Для создания устанавливаемого пакета запустите `./scripts/package.ps1` в PowerShell. Пакет и SHA-256 находятся в `artifacts/`. Сборка выполняется также в GitHub Actions.

Карточки CPU, RAM и GPU показывают общую нагрузку процессора, занятый объём оперативной памяти и максимум загрузки движков GPU. Недоступные счётчики не подменяются нулём.
