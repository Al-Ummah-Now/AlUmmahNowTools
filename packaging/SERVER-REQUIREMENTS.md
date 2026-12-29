### Which server release each page needs

Tools talks to the environment picked at sign-in (QA, stage or production). A page works there only once that
environment runs the server release below. Production runs the latest `vYYYY.MM.DD[.N]` tag of
[AlUmmahNow](https://github.com/Al-Ummah-Now/AlUmmahNow/tags) whose release run finished; QA runs `main`.
On an older server the Social sources page says it isn't there yet; an import step fails with its reason and Retry.
Keep this table current: a Tools PR that needs a new server route adds its row (docs/RELEASE.md).

| Page or step | Needs | First videos release |
|---|---|---|
| Sign-in, staff check (TA-10) | Auth client "Admin Tools (Desktop)" (AlUmmahNowAuth #470); admin-api `GET /api/admin/import/me` (AlUmmahNow #1715) | Auth: live since 2026-11-21; videos `v2026.11.21.5` |
| Import: channels, batches, uploads, sidecars, transcripts (TA-11) | AlUmmahNow #1715, #1719, #1720 | `v2026.11.21.5` |
| Import: New channel with its name and description in English and Arabic (#65) | AlUmmahNow #1814 (`nameLocalized`, `descriptionLocalized` on `POST /api/admin/import/channels`); Translate is `POST /api/translate/fields`, there since `v2026.11.16`. An older server keeps the English texts only | `v2026.11.25` |
| Import: a new channel for another owner (super admin) | `ownerId` on `POST /api/admin/import/channels` (AlUmmahNow #1715), `GET /api/content/users/search`, `contentPermissions` of `/api/admin/import/me`. The field is hidden from an account without `channels:manage`, `users:manage` and `channels:transfer` | `v2026.11.21.5` |
| Import: error reports to the Errors page (TA-11) | AlUmmahNow #1733 | `v2026.11.22` |
| Encode on this computer, Check step (TA-12) | AlUmmahNow #1736 (renditions, `/encoding`, `/delivery`) | `v2026.11.22` |
| Transcribe: Quran verse references (TA-13) | AlUmmahNow #1745 (`GET /api/admin/import/quran-index`) | `v2026.11.22.6` |
| Translate step from imported caption files (TA-20) | AlUmmahNow #1751 | `v2026.11.22.7` |
| Import: review bilingual caption title suggestions (TA-23) | AlUmmahNow #2161 (title suggestion and guarded existing-title update routes) | Pending first tagged videos release containing #2161 |
| Import: the original date of a video uploaded before | AlUmmahNow #2957, #2959 (`publishAt` on `POST /api/admin/import/items/:id/existing-sidecar`). On an older server that step fails with its reason and Retry; the date of a new import is then taken as a schedule and left out | Pending first tagged videos release containing #2959 |
| Imports view in videos admin (TA-8, web) | AlUmmahNow #1738 | `v2026.11.22.6` |
| Social sources: list, add, sync, schedule, turn off, remove (TA-13, super admin) | AlUmmahNow #1741 (`/api/admin/import/sources`) | `v2026.11.24` |
| Social sources: Cancel sync, YouTube Takeout files (TA-13) | AlUmmahNow #1752 (`/sources/:id/cancel`, `/sources/:id/takeout`) | `v2026.11.24` |
| Social sources: sync job state, log and Retry (TA-13) | `GET /api/content/jobs/:id` and its `/retry`; the attempts and log in them are AlUmmahNow #1738 | `v2026.11.22.6` |
| Social sources: Sync now and uploads hidden while uploads are off (TA-13) | AlUmmahNow #1755 (`GET /api/features`), #1756 (`404 feature_off`); without them uploads count as on | `v2026.11.24` |
| Desktop widgets: users, site visits, costs (Windows) | AlUmmahNow #2724 (`GET /api/widgets/summary`). On an older server each widget says it isn't ready yet and asks again every 15 minutes | `v2026.12.23.3` |
| Desktop widgets: the nine others, longer periods, comparisons (Windows) | AlUmmahNow #2726 (the names in the same address). Without it users, site visits and costs still work, and each of the others says this server doesn't have it yet | Pending first tagged videos release containing #2726 |
| Update notice and self-update (AUN-APP-UPDATES) | AlUmmahNow #1797, #1806, #1969, #1971 (`GET /api/v1/app-config`) with the app updates switch on; without it no update is offered | `v2026.11.24.8` |
