<!-- disk-hygiene:start (правило владельца 2026-11-19; источник: C:\Users\Firayzer\manage-pc\rules\disk-hygiene.md) -->
## Диск и уборка за собой (правило владельца, 19.11.2026)

Диск C: почти заполнен. Задача не должна оставлять после себя лишних гигабайт.

1. **Учёт.** Всё, что ты создаёшь вне Git размером больше 200 МБ (сборки, копии клиента, записи экрана, логи, кэши, диски VM и эмуляторов), записывай одной строкой в `.local/cleanup-manifest.jsonl` текущего проекта (`.local/` должна быть в `.gitignore`):
   `{"path":"...","gb":0.0,"task":"...","created":"YYYY-MM-DD","keep":"delete-after-task|until-accepted|permanent","why":"..."}`
   Пути вне проекта тоже: `AppData\LocalLow`, `%TEMP%`, AppData песочницы Codex, `C:\Outvokers*`, профиль `OutvokersTest`.
2. **Тестовые клиенты Unity.** Каждое новое сочетание companyName/productName создаёт кэш на 9–12 ГБ в `%USERPROFILE%\AppData\LocalLow\Unity\<Company>_<Product>` (и `LocalLow\<Company>\<Product>`) у того пользователя Windows, от которого запущен клиент, включая песочницу Codex и `OutvokersTest`. Используй одно постоянное тестовое имя на проект, не новое на каждую версию, сценарий или прогон. Если новое имя неизбежно, запиши его папки в манифест и удали их после задачи.
3. **Без полных копий на каждую попытку.** Работай в одной папке. Для сравнения держи одну базовую сборку и только изменённые файлы (или жёсткие ссылки), а не новую полную копию клиента на каждую репетицию, версию или кандидата.
4. **Убирай своё.** Записи `delete-after-task` удаляй сам после проверки и до сдачи, строго по буквальным путям из манифеста. В отчёте о сдаче укажи, сколько ГБ освобождено и что осталось.
5. **Логи.** Ротация: не больше 1 ГБ или 14 дней на папку логов. То, что нужно сохранить как доказательство, сжимай (`.zip`/`.zst`).
6. **Порог.** Перед тяжёлой работой (сборка, копия клиента, запись, эмулятор) проверь свободное место на C:. Если меньше 50 ГБ, остановись, ничего не переноси молча и сообщи владельцу топ‑10 записей манифеста по размеру.
7. **Не удалять никогда:** исходники, `.git`, реальные, рабочие и аккаунтные базы, бэкапы, учётные данные, ключи подписи, записи манифеста чужих задач и всё, чего нет в манифесте. Историческое (созданное до манифеста) чистит только владелец.

Если в этом файле есть более строгие правила удаления, действуют они; учёт в манифесте обязателен всегда.
<!-- disk-hygiene:end -->

# InvokersRu — rules for agents

Windows patcher that puts a Russian translation into Invokers: Titan Legacy (replaces the Ukrainian language slot),
plus the Codex pipeline that keeps the translation current. Players are non-technical; the owner reads Russian.

## Read before working

1. `kb/INDEX.md`, then only the one or two cards for your task. Project facts live in `kb/`, not in agent memory.
   A card that disagrees with the code is fixed in the same change.
2. Large docs in `docs/` only through a link from a card, only the needed section. History: `CHANGELOG.md`.
3. The owner operates releases through the control panel `Пульт InvokersRu.cmd` (`kb/workflow/control-panel.md`);
   keep its `-Json` status contracts in sync when changing the release scripts.
4. Routine work goes to Codex through `scripts/agents/Invoke-CodexTask.ps1` (`kb/workflow/codex-delegation.md`);
   the orchestrator reviews, tests and commits. Agent-to-agent text is English; owner reports are Russian, ≤ 10 lines.

## Boundaries

- Signing key `%LOCALAPPDATA%\InvokersRuReleaseKeys\update-signing-v1`: never read, print, copy or commit it.
- Publishing a translation release, a patcher release or a renewed signature reaches every player: only when the
  owner asks for it. Commits and pushes to `main` at the end of a task are allowed when the owner asked for them.
- The player's game folder (`%USERPROFILE%\AppData\LocalLow\Hit_Zone`) is read-only for agents; never write there
  and never close running game processes. Tests use hard-linked copies under `work\`.
- Shipped patchers parse signed JSON strictly (unknown fields are rejected): any manifest/profile schema change
  needs a new channel version, never an in-place field addition.
- Safety logic (Core transactions, backups, verifier, protection checks) changes only with tests; GUI changes are
  checked in the real window (`kb/infra/quirks.md`), not only by layout tests.
- Edit the original function or rule instead of adding an override next to it.

## Tests

`kb/workflow/testing.md`. Minimum for C# changes: build the touched projects with `work\dotnet-sdk-10.0.302\dotnet.exe`,
smoke tests `--fixture-free-only`, GUI layout tests when `src/InvokersRu.Gui` changed.
