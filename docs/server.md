# Сервер

## Запуск и провайдеры

```sh
dotnet run --project src/RTelemetry.Server
```

Development: `http://localhost:5180/`, Basic `dev:dev`, проект `dev`, ключ
`dev-key`. Production-конфигурация не содержит ключей. Пустой Dashboard:Password
отключает фронт и CSV (404); пустой AdminKey запрещает авторизацию удаления.

`RTelemetry:Storage:Provider`: `JsonLines` (по умолчанию, один процесс разработки)
или `Postgres`. PostgreSQL использует EF Core/Npgsql, применяет миграции при старте,
дедуплицирует по event Id через `ON CONFLICT DO NOTHING`. Сохраняется полный
конверт в jsonb и индексируемые поля. Индексы: проект/дата/версии,
проект/имя/время, проект/сессия/sequence, installId и время приёма.
JSON Lines не дедуплицирует повторные доставки; при удалении переписывает файлы.
Не запускайте несколько процессов на одном файловом каталоге.

Пример production EnvironmentFile (задайте реальные значения вне репозитория):

```ini
ASPNETCORE_ENVIRONMENT=Production
ASPNETCORE_URLS=http://127.0.0.1:5180
RTelemetry__Storage__Provider=Postgres
RTelemetry__Storage__ConnectionString=Host=127.0.0.1;Database=rtelemetry;Username=rtelemetry;Password=REPLACE_ME
RTelemetry__Projects__app__ApiKey=REPLACE_ME
RTelemetry__Dashboard__User=admin
RTelemetry__Dashboard__Password=REPLACE_ME
RTelemetry__AdminKey=REPLACE_ME
RTelemetry__RetentionDays=90
RTelemetry__RateLimit__RequestsPerMinutePerIp=120
RTelemetry__RateLimit__RequestsPerMinutePerProject=600
```

Для JsonLines задайте `RTelemetry__DataDirectory=/var/lib/rtelemetry`.
Срок хранения по умолчанию — 90 дней по receivedAtUtc. Общий параметр `RTelemetry__RetentionDays` и необязательный `RTelemetry__Projects__<project>__RetentionDays` задаются в днях. Очистка проверяет каждый проект при старте и каждые 6 часов. С момента, когда до истечения срока старейшей записи остаётся 14 дней, в журнале появляется предупреждение с проектом и датой. Для проектов со сроком менее 14 дней предупреждения начинаются при первой проверке.

Для исследовательского проекта задайте `RequireExportBeforeDeletion=true` в его настройках. Для проектов с обязательным допуском установки защита применяется автоматически. Очистка удаляет только истёкшие записи, вошедшие в подтверждённую выгрузку за последние сутки. Отметка хранится вместе с событием и переживает перезапуск. Подтверждение другого периода сохраняет отметки предыдущего архива. Пока подтверждения нет, данные остаются на месте. Если проект удалён из конфигурации, очистка приостанавливается. Для явного разового обхода защиты оператор может включить для конкретного настроенного проекта `AllowUnexportedDeletion=true` и выключить после очистки. Удаление по отзыву согласия применяется сразу ко всем событиям установки.

### Выгрузка перед очисткой

Администратор сайта или оператор вызывает одинаковый admin API через HTTPS. Выгрузка JSON содержит события с их свойствами и справочники наблюдавшихся имён событий, полей, платформ, версий приложения и контента. Период включителен по дате приёма UTC, до 366 дней. Сервер передаёт события потоком, в том числе когда за один день принято более 100 000 записей. При подтверждении он временно сохраняет идентификаторы записей в закрытом файле; после сверки SHA-256 обновляет отметки блоками. Имена и ответы анкет остаются в системе, которая их собирает. Даты и хранение ВКР определяет [исследовательский контракт, §8](study-contract.md) и политика сайта: 90 дней, выгрузки в конце раунда и минимум раз в 30 дней. См. [#12](https://github.com/RelaxerR/RTelemetry/issues/12).

```bash
# RT_ORIGIN, RT_ADMIN_KEY — из окружения оператора. Параметры периода замените нужными.
set -eu
umask 077
route="$RT_ORIGIN/v1/admin/projects/tbg/export"
period='from=2026-11-08&to=2026-11-30'
archive=tbg-2026-11.json
curl -fsS -H "X-RTelemetry-Admin-Key: $RT_ADMIN_KEY" "$route?$period" -o "$archive.part"
mv "$archive.part" "$archive"
digest=$(shasum -a 256 "$archive" | cut -d' ' -f1)
curl -fsS -X POST -H "X-RTelemetry-Admin-Key: $RT_ADMIN_KEY" -H "X-Export-SHA256: $digest" "$route/confirm?$period"
```

Сохраните архив в разрешённое политикой место. Вызов подтверждения сравнивает SHA-256 локальной копии с текущим набором за тот же период. При изменении данных сервер вернёт HTTP 409: выгрузите свежую копию и повторите подтверждение. Просмотр dashboard и CSV не разрешает очистку.
Старое офлайн-событие хранится этот период с момента приёма. Бэкапы требуют
отдельной политики удаления.

## API и защита

`POST /v1/batches`, заголовок `X-RTelemetry-Key`, тело — TelemetryBatch схемы 1.

| Ответ | Значение | Действие клиента |
|---|---|---|
| 200 | Пачка обработана; PostgreSQL не вставляет повторные Id | Удалить пачку |
| 400 | Некорректная схема | Удалить с диагностикой |
| 401 | Неизвестный проект / неверный ключ | Удалить с диагностикой |
| 410 | Установка удалена или сайт отказал в приёме | Удалить с диагностикой |
| 413 | Тело более 1 МиБ | Удалить с диагностикой |
| 429 | Превышен лимит IP или авторизованного проекта | Повторить с задержкой |
| 5xx / сеть | Временная ошибка | Повторить с задержкой |

Лимит IP применяется до разбора тела; лимит проекта — после авторизации.
Ключ клиентского приложения не является секретом. Админ-ключ и пароль Basic
не включайте в приложение. `GET /health` проверяет процесс, а не доступность БД.

Удалить данные установки во всех проектах:

```sh
curl -X DELETE "https://telemetry.example.com/v1/admin/installs/INSTALL_GUID" \
  -H "X-RTelemetry-Admin-Key: $RTELEMETRY_ADMIN_KEY"
```

Ответ содержит `deleted`; повторное удаление идемпотентно. Сервер хранит UUID
удалённой установки отдельно от событий и запрещает дальнейший приём для этого UUID.
В PostgreSQL проверка и запись пачки синхронизированы с удалением по UUID, включая
запросы к разным экземплярам сервера. Маркер не участвует в 90-дневной очистке событий.
Для нового участия сайт выдаёт новый UUID.

Пилот TBG требует свежую проверку сайта для каждой пачки. При запуске без Compose укажите
`RTelemetry__Projects__tbg__RequireInstallAuthorization=true`,
`RTelemetry__Projects__tbg__InstallAuthorizationUrl=https://<сайт>/api/research/authorization`
и `RTelemetry__Projects__tbg__InstallAuthorizationKey`. Этот ключ хранится только на
серверах. Сервер отправляет `POST` c JSON `{ "telemetryInstallId": "<UUID>" }` и заголовком
`X-Research-Authorization-Key`. Ответ 204 разрешает приём, 403 даёт клиенту 410.
При недоступности сайта или неожиданном ответе клиент получает 503 и сохраняет пачку
для повтора. Остальные проекты используют собственную конфигурацию.

## Статистика и CSV

`GET /` и `GET /?handler=Csv` защищены HTTP Basic. Фильтры: project,
from/to (UTC, включительно, по времени приёма), appVersion, contentVersion,
session. screen выбирает страницу карты, не сужает общую сводку и CSV.

Страница показывает количество событий/установок/сессий, имена событий,
SVG-карту click/miss, топ ближайших элементов для промахов, список сессий
и ленту выбранной сессии по sequence. Карта ограничена первыми 5000 точками.
Период не более 366 дней; свыше 100 000 событий сервер возвращает 413 с просьбой
сузить фильтры, включая экспорт. CSV содержит идентификаторы, версии, обе временные
метки и JSON props. Формулы табличных программ экранируются.

## Docker Compose

Задайте POSTGRES_PASSWORD, RTELEMETRY_PROJECT_KEY, RTELEMETRY_ADMIN_KEY и
RTELEMETRY_DASHBOARD_PASSWORD в окружении или локальном `.env` (не коммитить).

```sh
docker compose up --build -d
```

Postgres 16 хранит данные в volume собственного compose-проекта. Опубликован только
порт сервера на `127.0.0.1`. По умолчанию порт `5180`, код проекта `app`.
Для пилота TBG применяйте `docker-compose.pilot.yml` поверх `docker-compose.yml`.
Нужен Docker Compose с поддержкой [тега `!override`](https://docs.docker.com/reference/compose-file/merge/#replace-value).
Пара файлов настраивает только проект `tbg` и задаёт
`RTelemetry__Projects__tbg__RequireInstallAuthorization=true` без параметра окружения
для отключения проверки. Compose требует обе переменные окружения:

```ini
RTELEMETRY_INSTALL_AUTHORIZATION_URL=https://site.example.com/api/research/authorization
RTELEMETRY_INSTALL_AUTHORIZATION_KEY=REPLACE_WITH_SHARED_SITE_SECRET
```

Используйте фактический HTTPS-адрес сайта и тот же серверный секрет, который сайт
проверяет в `X-Research-Authorization-Key`. Выберите свободный `RTELEMETRY_HOST_PORT`
и храните параметры вне каталога сборки в файле с правами `600`.
Для пароля БД подходит `openssl rand -hex 32` (без разделителей строки подключения).
Используйте одинаковые параметры Compose для всех операций с этим стендом.
Команда `port server 8080` возвращает адрес и порт, опубликованные на хосте для этого стенда.

```sh
pilot_compose() {
  docker compose -p rtelemetry-qa --env-file ../qa.env \
    -f docker-compose.yml -f docker-compose.pilot.yml "$@"
}
pilot_compose config --quiet
pilot_compose up -d --build --wait
qa_upstream=$(pilot_compose port server 8080) &&
  curl --fail --retry 10 --retry-all-errors --retry-delay 1 "http://${qa_upstream}/health"
```

Для nginx на хосте определите адрес шлюза сети, через который proxy обращается к контейнеру:

```sh
docker network inspect rtelemetry-qa_default --format '{{(index .IPAM.Config 0).Gateway}}'
```

Запишите этот конкретный IP в `RTELEMETRY_TRUSTED_PROXY`, повторите `up -d --wait`.
При смене адреса сети обновите настройку. У каждого окружения свои ключ проекта,
пароль Dashboard, admin key и PostgreSQL. Клиенту выдаётся только ключ проекта.
Проверьте приём синтетической пачки, её появление в Dashboard и CSV, затем удаление из
обоих по `installId`. `GET /health` проверяет только процесс.

26.11.2026 на отдельном QA compose-проекте с PostgreSQL 16 на Linux проверены
сборка образа, приём синтетической пачки, дедупликация, Dashboard, CSV и удаление
по `installId` (повторное удаление вернуло `0`). Внешний клиент повторил проверку
через `https://telemetry.relaxerr-games.ru` с проверкой сертификата Let’s Encrypt.
Dashboard и CSV возвращали 401 без Basic, DELETE отвергал ключ проекта.
После удаления экспорт выбранной сессии содержал только заголовок.

Для QA с синтетическими событиями используется отдельный том. Перед началом сбора
участников владелец отдельно утверждает хранение резервных копий и обработку отзыва
при восстановлении. Включение БД телеметрии в бэкапы сайта требует явной настройки.
Для остановки QA выполните `pilot_compose stop`.

## systemd и nginx с HTTPS

```sh
dotnet publish src/RTelemetry.Server -c Release -o artifacts/server
```

Разместите publish в /opt/rtelemetry, создайте системного пользователя rtelemetry
и /etc/rtelemetry.env с правами 600. Пример unit:

```ini
[Unit]
Description=RTelemetry
After=network-online.target
Wants=network-online.target

[Service]
User=rtelemetry
Group=rtelemetry
WorkingDirectory=/opt/rtelemetry
EnvironmentFile=/etc/rtelemetry.env
ExecStart=/usr/bin/dotnet /opt/rtelemetry/RTelemetry.Server.dll
Restart=on-failure
StateDirectory=rtelemetry
NoNewPrivileges=true
ProtectSystem=strict
ProtectHome=true
PrivateTmp=true

[Install]
WantedBy=multi-user.target
```

После получения сертификата для своего домена подставьте в `proxy_pass` вместо
`UPSTREAM_ADDRESS` адрес с портом. Для пилота в Compose скопируйте вывод команды
`pilot_compose port server 8080`
(например, `127.0.0.1:5181`). Для systemd возьмите адрес с портом из
`ASPNETCORE_URLS` в `/etc/rtelemetry.env` (в примере выше — `127.0.0.1:5180`).

```nginx
server {
    listen 80;
    server_name telemetry.example.com;
    access_log off;
    error_log /dev/null crit;
    return 301 https://$host$request_uri;
}
server {
    listen 443 ssl;
    server_name telemetry.example.com;
    ssl_certificate /etc/letsencrypt/live/telemetry.example.com/fullchain.pem;
    ssl_certificate_key /etc/letsencrypt/live/telemetry.example.com/privkey.pem;
    access_log off;
    error_log /dev/null crit;
    client_max_body_size 1m;
    location / {
        proxy_pass http://UPSTREAM_ADDRESS;
        proxy_set_header Host $host;
        proxy_set_header X-Forwarded-For $remote_addr;
        proxy_set_header X-Forwarded-Proto $scheme;
    }
}
```

ForwardedHeaders доверяет loopback proxy по умолчанию ASP.NET. Для Docker или
внешнего proxy задайте точные IP через `RTelemetry__TrustedProxies__0` (и следующие индексы)
и ограничьте сетевой доступ. Не доверяйте произвольному X-Forwarded-For из интернета.
Проверяйте журналы nginx/systemd: IP и сырые события не должны сохраняться.
На QA-стенде проверены отдельный виртуальный хост nginx, сертификат своего
поддомена и доступность основного сайта после reload. В конфигурации обоих
HTTP/HTTPS-блоков отключены access log и запись клиентских ошибок; маркер
тестового запроса отсутствовал в активных журналах nginx. Для этого стенда
использован Compose. Приведённый выше unit systemd отдельно не проверялся.

## Тесты

`dotnet test tests/RTelemetry.Server.Tests` использует WebApplicationFactory и
временный JSON-каталог. PostgreSQL-тест включается переменной окружения `RTELEMETRY_TEST_POSTGRES` (строка подключения), и требует отдельную тестовую базу. Не задавайте production
connection string: тест выполняет операции очистки.
