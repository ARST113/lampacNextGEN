# Zetflix

Онлайн-источник **Zetflix** — второй фронт балансера **Alloha v2**. Устроен так же, как `Aladin`, но со своим вебмастерским токеном и своим адресом плеера: API общий (`https://apbugall.org/v2`), CDN-фронт — `https://tories-as.stloadi.live`.

Своего парсера страниц у модуля нет: каталог и потоки отдаёт платформа, модуль только собирает из ответов пункты Lampa.

> Ранее в этом README было написано, что модуль работает через Playwright и требует `kinopoisk_id`. Это устарело: Playwright-ветка удалена, источник работает через балансер. Единственный след старой архитектуры — пустой файл `Service.cs` (lampac кеширует перечень файлов модуля, файл должен существовать).

## Файлы

| Файл | Назначение |
|---|---|
| `Controller.cs` | Поиск, сезоны/переводы, резолв потока, проксирование HLS |
| `ModInit.cs` | Регистрация модуля, `ModuleInvoke.Init`, `with_search`, тег качества |
| `ModuleConf.cs` | Настройки: `apihost`, `linkhost`, `token`, `secret_token`, `localip`, `m4s`, `reserve` |
| `ZetflixBorth.cs` | Подпись `Borth` из `viewporti` плеера для `POST /bnsi/movies/{id}` |
| `ZetflixGuard.cs` | Токен защиты `Accepts-Controls`, живёт около 90 секунд |
| `ZetflixWsSession.cs` | WebSocket-сессия плеера: телеметрия и `edge_hash` |
| `Service.cs` | Заглушка (см. выше) |

## Как получается поток

1. `GET {apihost}/movies/search?imdb=…&kp=…` (или `movies/token/{orid}`) с `Authorization: Bearer {token}` → карточка, переводы, сезоны.
2. `POST {linkhost}/bnsi/movies/{id}` с `token`, `Borth`, `av1` → `hlsSource` (качества + `reserve`) и ключи WS-сессии `pnr`/`pnk`.
3. Если `bnsi` ничего не вернул, `Borth` пересчитывается из HTML плеера (`ComputeFromHtmlAsync`).
4. WebSocket поднимает `edge_hash`; он и токен `/sarn` подставляются в запрос плейлиста как `Accepts-Controls`.
5. Плееру отдаются ссылки вида `lite/zetflix/stream?k=p&q=1080&lvl=-1&u=<base64 url>` — сегменты и плейлисты идут через streamproxy.
6. При включённом `reserve` к каждому качеству добавляется резервный CDN: `url or reserve`.

## Маршруты

| Маршрут | Что отдаёт |
|---|---|
| `lite/zetflix` | Фильм (переводы) или сезоны/серии |
| `lite/zetflix/video`, `lite/zetflix/video.m3u8` | Плеер, плейлист |
| `lite/zetflix/stream` | Прокси сегментов и плейлистов |
| `lite/zetflix-search` | Поиск по названию (spider) |

## Качество

- `m4s: false` (по умолчанию) — 2160p площадка отдаёт только в AV1, поэтому качества 2160/1440 уводятся в конец списка: по умолчанию играет H.264 1080p без чёрного экрана на устройствах без AV1.
- `m4s: true` — включаются AV1 и 2160p.
- `OnlineApiQuality` возвращает `~ 2160p`, если `m4s` включён (в том числе через `kitconf` для профиля), иначе `~ 1080p`.

## Конфигурация в `init.conf`

```jsonc
"Zetflix": {
  "enable": true,
  "displayname": "Zetflix",
  "displayindex": 510,
  "token": "…",
  "linkhost": "https://tories-as.stloadi.live",
  "apihost": "https://apbugall.org/v2",
  "m4s": false,
  "reserve": true,
  "spider": true,
  "httpversion": 2
}
```

## Параметры

- **`token`** — вебмастерский токен балансера (свой, не как у `Aladin`).
- **`secret_token`** — второй токен площадки; пустой означает обычный путь через `bnsi`.
- **`linkhost`** — адрес плеера/CDN (`https://tories-as.stloadi.live`).
- **`apihost`** — адрес API каталога (`https://apbugall.org/v2`).
- **`m4s`** — AV1 и качества 1440p/2160p; `false` — H.264 до 1080p.
- **`reserve`** — подмешивать резервные CDN к каждому качеству.
- **`localip`** — подставлять в запрос внешний IP сервера, а не клиента.

## Грабли

- `Accepts-Controls` живёт около 90 секунд: его нельзя кешировать вместе с плейлистом, иначе часть серий начинает отдавать `403` в середине просмотра.
- `apihost` общий с `Aladin` и `Alloha` — при отказе балансера падают все три источника сразу. Фронты (`scalp-as` и `tories-as`) разные, API один.
- Токен один на вебмастера: после смены ключа на площадке модуль перестаёт получать каталог, при этом остальные модули могут продолжать работать.
