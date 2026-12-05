# AgentMemories — game-server-dotnet-kestrel

Đọc file này đầu phiên. Mỗi feature có thư mục riêng dưới `features/`; file `00_summary.md` trong mỗi thư mục là RESUME.

| Thư mục | Trạng thái | RESUME |
| --- | --- | --- |
| `features/req-review/` | DONE 2026-10-26 — v1.0 → v1.1 (rev 2) → owner trả lời TBD (04) + thiết kế lại (05) → `Requirements/Game_Server_System_Requirements_v1.2.md` **rev 4** (owner duyệt vòng 2 11/11, vòng 3 R3-17-login; xác minh Couchbase transactions 06; Leaderboard/League ngoài phạm vi framework); không còn [MẶC ĐỊNH], không còn [VERIFY] chặn P0 | `features/req-review/00_summary.md` |
| `features/p0-speckit/` | DONE 2026-10-27 (merged main) — Spec Kit; 001 platform-core DONE (+ review fixes), 002 identity-session DONE, 003 sample-game DONE, 004 GM DONE, 005 observability-ops DONE, 006 unity-sdk DONE (+ review fixes) — P0 6/6 slice xong, merged + pushed | `features/p0-speckit/00_summary.md` |
| `features/p05-speckit/` | IN PROGRESS 2026-10-28 — P0.5 (007–013) rồi P1; 007 gm-security, 008 gate-ban, 009 identity-providers DONE (nhánh local, chưa merge/push); tiếp: 010 jobs-account-deletion | `features/p05-speckit/00_summary.md` |
| `features/gm-tool/` | PAUSED 2026-11-09 (owner quay lại phiên sau) — GM-1 = 017 XONG, GM-2 = 018 XONG (merge + push); thiết kế mới MỘT URL + control plane trung tâm đã chốt (`02_single_url_multi_env.md`); kế tiếp: owner xác nhận tag v0.8.0 → CP-1 `gm-token-auth` | `features/gm-tool/00_summary.md` |
| `features/improve-r2/` | IN PROGRESS 2026-12-02 — vòng cải tiến 2 từ friction log deadgate-server (FG-031..053): 019 storage-footprint → 020 query-route → 021 ops-devtools → 022 sdk-testkit → 023 iap, một tag cuối vòng | `features/improve-r2/00_summary.md` |
| `features/improve-r3/` | IN PROGRESS 2026-12-05 — vòng cải tiến 3: mọi mục còn nợ của friction log (025 store-analytics → 026 aggregate-evolution → 027 economy J → 028 identity K), tag `v0.8.1`, owner duyệt push cuối vòng | `features/improve-r3/00_summary.md` |

Code ở `src/`, `modules/`, `samples/`, `tests/`; specs Spec Kit ở `specs/`. Tài liệu yêu cầu (v1.0, v1.1 rev 2, **v1.2 rev 4 = hiện hành**) nằm trong `Requirements/` — thư mục này bị gitignore, không có trên remote.
