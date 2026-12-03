# Aladin

Онлайн-источник **Aladin** (`ModuleConf`) — балансер на базе Alloha v2: API `https://apbugall.org/v2`, CDN-фронт `https://scalp-as.stloadi.live`. Своего парсера страниц нет: каталог, переводы и потоки приходят от платформы.

## Файлы

| Файл | Назначение |
|---|---|
| `Controller.cs` | Поиск, фильмы/сезоны/переводы, резолв потока, отдача плеера |
| `ModInit.cs` | Регистрация модуля, `ModuleInvoke.Init`, `with_search("aladin")`, тег качества |
| `ModuleConf.cs` | Настройки: `apihost`, `linkhost`, `token`, `secret_token`, `localip`, `m4s`, `reserve` |
| `AladinBorth.cs` | Подпись `Borth` из `viewporti` плеера для `POST /bnsi/movies/{id}` |
| `AladinGuard.cs` | Токен защиты `Accepts-Controls` (`/sarn`), живёт около 90 секунд |
| `AladinWsSession.cs` | WebSocket-сессия и `AladinSessionManager`: телеметрия плеера и `edge_hash` |
| `init.merge.example.json` | Пример секции `Aladin` для слияния в `init.conf` |

## Как получается поток

1. `GET {apihost}/movies/search?imdb=…&kp=…` или `movies/token/{orid}` с `Authorization: Bearer {token}` → карточка, переводы, сезоны. Результат кешируется на 4 часа.
2. `POST {linkhost}/bnsi/movies/{id}` с `token`, `Borth`, `av1`, `autoplay=0`, `audio` → `hlsSource` (качества и `reserve`) плюс ключи WS-сессии `pnr`/`pnk`.
3. Если `bnsi` вернул пусто, `Borth` пересчитывается из HTML плеера (`ComputeFromHtmlAsync`), запрос повторяется.
4. По `pnr`/`pnk` поднимается `AladinWsSession`; из сокета приходит `edge_hash`, который вместе с токеном `/sarn` составляет `Accepts-Controls` для плейлиста.
5. Качества раздаются через `HostStreamProxy(..., force_streamproxy: true)` — сегменты идут через штатный streamproxy lampac.
6. При включённом `reserve` к каждому качеству подмешивается резервный CDN: `url or reserve`.

## Маршруты

| Маршрут | Описание |
|---|---|
| `lite/aladin` | Выдача переводов (фильм) или сезонов/серий |
| `lite/aladin/video` | Плеер и ссылки на видео |
| `lite/aladin/video.m3u8` | Плейлист HLS |
| `lite/aladin-search` | Поиск по названию (spider) |

## Качество

- `m4s: false` (по умолчанию в коде) — 2160p площадка отдаёт только в AV1, поэтому качества 2160/1440 уводятся в конец списка: по умолчанию играет H.264 1080p.
- `m4s: true` — включаются AV1 и 2160p, в шаблон сезона попадает метка `2160p`.
- `OnlineApiQuality`: `~ 2160p` при `m4s`, иначе `~ 1080p` (учитывается `kitconf` профиля).

## Конфигурация в `init.conf`

```jsonc
"Aladin": {
  "enable": true,
  "displayname": "Aladin",
  "displayindex": 512,
  "token": "22c8122334d050de1bfc97bd08aa5e",
  "linkhost": "https://scalp-as.stloadi.live",
  "apihost": "https://apbugall.org/v2",
  "m4s": false,
  "reserve": true,
  "spider": true,
  "httpversion": 2
}
```

## Параметры

- **`token`** — вебмастерский токен балансера.
- **`secret_token`** — второй токен площадки; пустой означает обычный путь через `bnsi`.
- **`linkhost`** — адрес плеера/CDN (`https://scalp-as.stloadi.live`).
- **`apihost`** — адрес API каталога (`https://apbugall.org/v2`).
- **`m4s`** — AV1 и качества 1440p/2160p; `false` — H.264 до 1080p.
- **`reserve`** — подмешивать резервные CDN к каждому качеству.
- **`localip`** — подставлять в запрос внешний IP сервера, а не клиента.
- **`spider`** — сквозной поиск по названию в Lampa.

## Грабли

- `Accepts-Controls` живёт около 90 секунд. Его нельзя кешировать вместе с плейлистом: в середине серии CDN начнёт отвечать `403`.
- Подпись `Borth` привязана к `viewporti` и к моменту запроса; пересчёт из HTML нужен, когда платформа поменяла плеер.
- `apihost` общий с `Zetflix` и `Alloha`: отказ балансера роняет все три источника. Различаются только фронты (`scalp-as` / `tories-as`) и вебмастерские токены.
