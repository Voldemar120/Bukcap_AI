# UE Backup Agent: SmartScreen и разрешение запуска (для ИТ)

Документ описывает, почему при запуске `UeBackupAgent.exe` появляется окно Microsoft Defender
SmartScreen и какие варианты есть у службы безопасности. Все данные актуальны для сборки
`1.0.0+6508d38` (подписана локальным сертификатом подписи кода).

## Что за приложение

- Назначение: локальный агент резервного копирования проектов Unreal Engine; копирует каталоги проекта
  на SMB-шару, ведёт версии, показывает прогресс, работает в трее и через локальный веб-интерфейс
  (`http://127.0.0.1:5089`, только loopback, токен на процесс).
- Распространение: внутреннее, без инсталлятора; один exe + dll рядом.
- Сетевые обращения: только чтение проектных папок и запись на указанную шару; внешних соединений нет.

## Текущее состояние файла

| Параметр | Значение |
| --- | --- |
| Файл | `UeBackupAgent.exe` |
| SHA-256 | `83325D7E7263983FA1B8E93FE933E6988E9348CF800861DCCB8B50CD27F7EE13` |
| Размер | 209 920 байт |
| Подпись Authenticode | есть, `Valid` |
| Издатель | `CN=UE Backup Agent (local dev), O=Local development, C=BY` |
| Отпечаток сертификата | `4A8C9F23F6839B820067EA06EB8FBA63D65C298B` |
| Срок действия | до 10.12.2029 |
| Mark-of-the-Web | отсутствует |

## Почему появляется предупреждение

SmartScreen проверяет **репутацию** приложения, а не только подпись. Самоподписанный сертификат
убирает «Unknown publisher», но репутации не создаёт, поэтому окно «Windows protected your PC»
продолжает появляться (настройка «Reputation-based protection → Check apps and files» включена).

## Варианты для ИТ (по возрастанию предпочтительности)

### 1. Разрешить приложение политикой (AppLocker / WDAC)

Готовые правила: `docs/applocker-ueba.xml` (по пути установки, по издателю и по хешу). Публичный
сертификат подписи для развёртывания: `docs/UEBA-dev-codesign.cer`.

```powershell
# проверка файла правил без применения
Set-AppLockerPolicy -XmlPolicy .\docs\applocker-ueba.xml -Merge -WhatIf

# применение
Set-AppLockerPolicy -XmlPolicy .\docs\applocker-ueba.xml -Merge
Get-AppLockerPolicy -Effective -Xml | Out-File .\applocker-effective.xml
```

Важно: AppLocker **разрешает запуск, но не убирает окно SmartScreen** — это разные подсистемы.
Применяется вместе с вариантом 2 или 3.

### 2. Отключить проверку SmartScreen для приложений (GPO)

`Computer Configuration → Administrative Templates → Windows Components → File Explorer →
Configure Windows Defender SmartScreen` = **Disabled** (или, при наличии AppLocker-allow-list,
допустимо `Enabled` + уровень «Warn» с исключением внутренних приложений).

Это единственный способ гарантированно убрать окно для неподписанного сертификатом публичного CA
приложения. Рекомендуется в паре с AppLocker/WDAC из варианта 1, чтобы не снижать защиту.

### 3. Подписать сертификатом публичного CA (OV/EV)

- OV-сертификат: репутация появляется постепенно, у новых сборок окно может сохраняться.
- EV-сертификат: репутация сразу, окно не появляется.
- После получения сертификата подпись выполняется скриптом проекта:

```powershell
powershell -ExecutionPolicy Bypass -File tools\Sign-Local.ps1 -Thumbprint <отпечаток> -TimestampServer http://timestamp.digicert.com
```

## Рекомендуемая конфигурация

1. Установить приложение в `C:\Program Files\UEBackupAgent\` (каталог, недоступный для записи
   обычным пользователям) — это также убирает предупреждение «Open File — Security Warning» при
   запуске из приложений, работающих с повышенными правами.
2. Развернуть сертификат подписи в **Trusted Publishers** через GPO.
3. Включить правила AppLocker из `docs/applocker-ueba.xml`.
4. При необходимости отключить SmartScreen для приложений через GPO (пункт 2).

## Проверка на машине пользователя

```powershell
Get-AuthenticodeSignature 'C:\Program Files\UEBackupAgent\UeBackupAgent.exe' | Format-List Status, SignerCertificate
Get-AppLockerPolicy -Effective -Xml
```

## Контакты/владельцы

Владелец приложения и ответственный за сборку: разработчик проекта (см. репозиторий).
