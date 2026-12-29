# LogKit

유니티 게임 로그 수집 → 로컬 버퍼링 → 5초 주기 서버 전송 → CSV/요약 집계까지 한 번에 처리하는 경량 파이프라인.

```
logkit/
├─ package/   유니티 패키지 (UPM). 다른 프로젝트에서 git URL로 설치한다.
├─ server/    공통 로그 수신 서버 (ASP.NET Core 8, 의존성 없음)
│  ├─ core/   수신·분석 서버가 함께 쓰는 저장 코어
│  ├─ deploy/ 상시 배포용 숨김 실행 런처·자동시작 등록 파일
│  └─ tests/  서버 테스트 (xUnit)
├─ tools/     운영 스크립트 (프로젝트 키 발급, 프로젝트 프로비저닝)
├─ LogKit.sln
└─ README.md
```

`server/core/`는 별도 저장소([Bo-sung/logkit-core](https://github.com/Bo-sung/logkit-core))의 Git 서브모듈이다. 처음 받을 때는 `git clone --recurse-submodules https://github.com/Bo-sung/logkit.git`으로 복제한다.

## 데이터 흐름

```
Play 중 수집 → 기록 워커가 로컬 JSONL에 덧붙임 → 전송 워커가 5초마다 새로 쌓인 줄만 파트로 gzip POST (종료 시 마무리 파트)
→ 서버는 크기·키만 검사해 수신함(inbox)에 저장하고 즉시 202
→ 수신함 처리기가 쌓인 파일을 몰아서 파트 저장 → 세션마다 통합 CSV 재구성·월별 요약 재계산 한 번 + raw 보존
(전송 실패 시 진행 위치를 남겨 다음 주기·다음 기동에 이어 보냄 — 같은 파트 재전송은 서버가 교체, 멱등)

Count/Measure로 모은 플레이 지표(성공 횟수 등)는 배치와 함께 전송 → 세션·월 단위 집계 + 성공률 같은 파생 지표 자동 계산

서버 브라우저(/) 열람 → 월별 세션 목록 · 항목 검색 · 지표 집계 · CSV/raw 내려받기 · 세션/월 삭제
```

## 유니티 패키지 설치

Package Manager → `Add package from git URL`:

```
https://github.com/Bo-sung/logkit.git?path=package#v0.12.0
```

- `#v0.12.0` 태그로 버전 고정을 권장한다. 최신이면 태그 부분을 생략한다.
- 오프라인 프로젝트는 `package/` 폴더를 대상 프로젝트의 `Packages/` 아래에 통째로 복사해도 된다(embedded package).

### 사용법

부트스트랩은 자동이다(`RuntimeInitializeOnLoadMethod`). 코드에서는 바로 호출한다:

```csharp
using LogKit;

GameLogger.Info("Combat", "보스 격파");
GameLogger.Warn("System", "메모리 부족");
GameLogger.Data("Info", "Run", "런 종료", new MetricSample { key = "RunDuration" });

// 지표 — 개발 빌드에서는 LogKit 서버, 릴리스 빌드에서는 PostHog session_end에 자동 첨부된다
GameLogger.Count("EnemyDefeated");   // 발생 횟수 +1
GameLogger.Measure("RunDuration", 5); // 값 기록(횟수 + 합계 → 평균 자동 계산)

// 제품 이벤트 — 개발/에디터에서는 LogKit(Event 카테고리), 릴리스 빌드에서는 PostHog(/batch/)로 전송
GameLogger.Track("run_end", new MyRunSummary { gold = 1200, column = 4 });
GameLogger.TrackJson("rebirth", "{\"tier\":2,\"total_gold\":54000}");

// 첫 실행 동의 팝업 (릴리스 빌드는 기본 Opt-in: 동의 전 0바이트 전송, 익명 ID도 미생성)
if (!GameLogger.HasConsentDecision)
{
    ShowTelemetryConsentPopup(
        onAgree: () => GameLogger.SetTelemetryEnabled(true),   // 즉시 PostHog 시작 + session_start 전송
        onDecline: () => GameLogger.SetTelemetryEnabled(false) // 거부 저장 + 로컬 익명 ID 삭제
    );
}

// 게임 설정 화면용 텔레메트리 토글 (언제든 철회 가능, false 시 익명 ID 즉시 삭제)
GameLogger.SetTelemetryEnabled(false);
// 로컬 전용 릴리스(LOGKIT_RELEASE_BACKEND=local)에서 사용자 오류 제보용 ZIP 내보내기 (외부 전송 없음)
string zipPath = GameLogger.ExportLocalLogs();
GameLogger.OpenLocalLogFolder();
```

- 스팀 출시용 영문·한글 개인정보처리방침 템플릿과 첫 실행 동의 팝업 문구, PostHog 대시보드 `Discard client IP data` 체크리스트는 [`docs/PRIVACY_POLICY_TEMPLATE.md`](docs/PRIVACY_POLICY_TEMPLATE.md)에 준비되어 있다.

### 개발 및 릴리스 빌드별 로그 설정

| 빌드 / 릴리스 백엔드 | 로컬 저장 | 외부 전송 | 수집·동작 범위 | 빌드 환경변수 (`LogKitBuildStep`) |
| --- | --- | --- | --- | --- |
| **Editor / 일반 개발 빌드** | O (`Logs/`) | O (기본) / X (`LOGKIT_DEVELOPMENT_UPLOAD=disabled`, `uploadInEditor=false`) | Unity 콘솔 + `Info`/`Warn`/`Error`/`Data`/`Track` + `Count`/`Measure` | `LOGKIT_SERVER_URL`, `LOGKIT_UPLOAD_KEY` (선택: `LOGKIT_DEVELOPMENT_UPLOAD=disabled`) |
| **Development GCP** | X | 전용 동의와 표본 추출 후 최대 1건 | [세션 요약 API와 CI 설정](package/README.md#gcp-세션-요약) | `LOGKIT_DEVELOPMENT_UPLOAD=gcp`, `LOGKIT_GCP_INGEST_URL`, `LOGKIT_GCP_BUILD_NO`, `LOGKIT_GCP_SAMPLE_BPS` |
| **Release: `local`** (로컬 전용 진단) | O (`Logs/Local/`) | **X (0바이트)** | 기존 JSONL·`metrics.json`·모든 `GameLogger` API + 실행 환경(`LogKit.Env`) + 구간별 성능(`LogKit.Perf`) + 종료 요약(`summary.json`) + 민감정보 마스킹 + 7일/100MB 자동 정리. 서버 URL·키 없이 빌드/실행되며 추후 `logkit` 전환 시에도 자동 업로드되지 않음 | **`LOGKIT_RELEASE_BACKEND=local`** 단독으로 가능 (선택: `LOGKIT_LOCAL_RETENTION_DAYS`, `LOGKIT_LOCAL_MAX_SIZE_MB`) |
| **Release: `disabled`** | X | **X (0바이트)** | 로컬 파일 생성·외부 전송 모두 완전 비활성화 | `LOGKIT_RELEASE_BACKEND=disabled` |
| **Release: `posthog`** (기본값) | X | O (Opt-in 동의 후) | `session_start` · `session_end`(지표 포함) · `Track`/`TrackJson` (세션당 60건) · 중복 제거 `$exception` (세션당 20건, PII 마스킹, `$process_person_profile=false`) | `LOGKIT_POSTHOG_API_KEY` (`phc_...`), `LOGKIT_POSTHOG_HOST` |
| **Release: `logkit`** | O (`Logs/`) | O (Opt-in 동의 후) | 개발 빌드와 동일한 LogKit 서버 파이프라인 | `LOGKIT_RELEASE_BACKEND=logkit`, `LOGKIT_SERVER_URL`, `LOGKIT_UPLOAD_KEY` |
| **Release: `gcp`** | X | 전용 동의와 표본 추출 후 최대 1건 | [세션 요약 API와 CI 설정](package/README.md#gcp-세션-요약) | `LOGKIT_RELEASE_BACKEND=gcp`, `LOGKIT_GCP_INGEST_URL`, `LOGKIT_GCP_BUILD_NO`, `LOGKIT_GCP_SAMPLE_BPS` |

GCP는 개발과 릴리스 빌드에서 각각 선택한다. 에디터 플레이 모드는 기존 설정을 따른다. 기존 7개 항목은 `SetGcpConsent`로 유지한다. 0.12.0부터 게임 내 이동 경로, 스킬 구매 시각, 분당 재화, 성장과 종료 정보를 수집하려면 [확장 통계 전용 동의](package/README.md#확장-통계-v2)를 받아야 한다. 기존 로그와 키를 사용하지 않는다. IAM 전용 Cloud Run에 대한 직접 호출은 인증 없이 거절된다.

#### `local` 모드와 사용자 텔레메트리 동의 설정의 우선순위
1. **외부 전송 백엔드(`posthog` / `logkit`)**: `GameLogger.SetTelemetryEnabled(bool)` · `RequireConsentInRelease`(기본 `true`)에 따라 사용자 동의 전에는 비활성(`Disabled`, 외부 통신 0바이트) 상태를 유지한다.
2. **로컬 전용 백엔드(`local`)**: 외부 통신이 0바이트이고 익명 추적 ID(`LogKit.AnonymousId`)를 생성하지 않으므로, **사용자 외부 텔레메트리 동의/거부 상태(`IsTelemetryEnabled`, `HasConsentDecision`)와 무관하게** 로컬 진단 로그를 기록한다. `SetTelemetryEnabled(true/false)` 호출은 외부 텔레메트리 선호만 저장하며 `local` 기록을 중단시키거나 PostHog를 활성화하지 않는다.
3. **완전 비활성화(`disabled`)**: 동의 상태와 무관하게 로컬 기록과 외부 전송을 모두 비활성화한다.
4. **로컬 전용 로그의 추후 자동 업로드 방지(3중 방어)**:
   - 물리 경로 분리: `Application.persistentDataPath/Logs/Local/` 하위에 저장(Steam Cloud에서 `Logs/` 제외 규칙 유지 + 구버전 LogKit의 `Logs/*.jsonl` 스캔에서도 원천 격리).
   - 헤더 표시: 모든 로컬 전용 세션 첫 줄에 `"localOnly":true` 기록.
   - 업로드기 이중 차단: `LogFileWriter.GetUploadableFilePaths()`와 `LogShipper.Ship()` 모두 `localOnly == true` 파일을 업로드·격리·삭제하지 않고 건너뛴다.

#### CI/CD에서 `local` 모드 빌드 및 검증 방법
- 릴리스 파이프라인에 **`LOGKIT_RELEASE_BACKEND=local`** 한 줄만 설정한다(`LOGKIT_SERVER_URL`, `LOGKIT_UPLOAD_KEY`, `LOGKIT_POSTHOG_API_KEY`, `LOGKIT_POSTHOG_HOST` 불필요 — 다른 시크릿이 CI 환경에 남아 있어도 `local` 빌드 산출물에는 모두 제외된다).
- 프로젝트별 보관 정책이 필요하면 선택 변수 `LOGKIT_LOCAL_RETENTION_DAYS`(기본 `7`)와 `LOGKIT_LOCAL_MAX_SIZE_MB`(기본 `100`)를 추가한다.
- CI 검증 체크:
  1. 빌드 로그에 `[LogKit] 릴리즈 빌드 설정(Local 전용)을 넣었습니다: 외부 전송 비활성화, 서버 주소·인증 키 제외됨` 출력 확인.
  2. 빌드 완료 후 작업 트리 `Assets/Resources/LogKitBuildConfig.json` 잔류 0건 확인.
  3. `LOGKIT_TEST_UNITY`를 Unity 실행 파일 경로로 설정하고 `dotnet test LogKit.sln -c Release --filter UnityContractTests`를 실행해 에디터와 빌드 계약을 99개 이상 검사한다.

설정은 씬에 `GameLogger` 컴포넌트를 배치해 Inspector에서 덮어쓸 수 있다(없으면 코드 기본값).

| 설정 | 기본값 | 설명 |
| --- | --- | --- |
| Development Server Url | `http://localhost:5000/api/logs` | 에디터·Development Build에서 사용 |
| Release Server Url | `http://localhost:5000/api/logs` | 릴리스에서 `Release Backend=LogKit`으로 명시한 경우에만 사용 |
| Api Key | (필수, 비워 두지 않는다) | 개발 빌드 LogKit 업로드 키. 서버 `Projects`에 등록한 키와 같아야 한다 |
| Release Backend | `PostHog` | 릴리스 빌드 전송 대상 (`PostHog` \| `Local` \| `Disabled` \| `LogKit`). `Local`은 외부 통신 없이 로컬 진단만 저장하며, `PostHog` 선택 시 API 키가 비어 있으면 안전하게 비활성화된다 |
| Local Retention Days | `7` | `Local` 모드 로그 최대 보관 기간(일). 초과 세션은 오래된 것부터 자동 삭제 |
| Local Max Size Megabytes | `100` | `Local` 모드 로그 폴더 최대 누적 용량(MB). 초과 시 오래된 미잠금 세션부터 자동 삭제(현재 세션 보호) |
| Record Environment Info | `true` | `Local` 모드 시작 시 OS·CPU·코어·GPU·RAM·VRAM·그래픽 API·해상도·품질·빌드 GUID 1회 자동 기록(기기명·고유 ID 제외) |
| Record Performance Diagnostics | `true` | `Local` 모드에서 구간별 평균 FPS·1% Low FPS·P95/P99/Max 프레임 시간·프로세스/GPU 메모리·GC 지표를 자동 집계(실측 불가 항목은 `unavailable`로 명시) |
| Performance Sample Interval Seconds | `10` | `Local` 모드 성능 집계 구간 주기(초) |
| Scrub Sensitive Info In Local Logs | `true` | `Local` 모드에서 사용자 계정 경로·SteamID64·IPv4·API 키·Bearer 토큰·비밀번호·이메일 자동 마스킹 |
| Write Local Summary Report | `true` | `Local` 모드 세션 종료 시 `{세션ID}.summary.json` 요약 리포트 자동 생성 |
| PostHog Host | `https://us.i.posthog.com` | PostHog 수집 호스트 (EU 클라우드는 `https://eu.i.posthog.com`) |
| PostHog Api Key | (비움) | PostHog Project API Key (`phc_...`). 빌드 환경변수 `LOGKIT_POSTHOG_API_KEY` 또는 `GameLogger.ConfigurePostHog(...)`로 주입 |
| Require Consent In Release | true | 릴리스 외부 텔레메트리(`PostHog`/`LogKit`) 엄격 Opt-in 모드. `true`(기본)이면 `GameLogger.SetTelemetryEnabled(true)` 호출 전까지 0바이트 전송·익명 ID 미생성 (`Local` 모드에는 미적용) |
| Capture Release Exceptions | true | 릴리스 `PostHog` 모드에서 Unity `Error`/`Exception`을 중복 제거·PII 마스킹 후 `$exception`으로 전송 |
| Capture Unity Logs | true | 개발/에디터·`Local` 모드에서 `Debug.Log` 계열 자동 캡처 |
| Flush Interval Seconds | 5 | 큐 → 로컬 파일 기록 주기 |
| Upload Interval Seconds | 5 | 새로 쌓인 로그를 서버로 보내는 주기. 0 이하면 종료 때만 보낸다 |
| Upload On Quit | true | 종료 시 남은 로그 마무리 전송 |
| Retry Pending On Startup | true | 기동 시 미전송 파일 재전송 |
| Request Timeout Seconds | 5 | HTTP 타임아웃 |

- 키와 주소를 넣는 우선순위는 **CI 환경변수 > `UserSettings/LogKitLocal.json` (`Tools > LogKit > 설정 및 상태` 창) > Inspector/`Configure`** 순이다. CI에서는 환경변수(`LOGKIT_SERVER_URL`/`LOGKIT_UPLOAD_KEY` 또는 릴리스용 `LOGKIT_POSTHOG_API_KEY`)를 쓰고, 개발 PC 로컬 빌드에서는 `Tools > LogKit > 설정 및 상태` 창에 한 번만 저장해 두면 환경변수 없이 `Build` 버튼만으로 개발(LogKit)·릴리스(PostHog) 설정이 자동 주입된다(빌드가 끝나면 임시 `Resources/LogKitBuildConfig.json`은 즉시 삭제된다).
- 로컬 버퍼: `Application.persistentDataPath/Logs/{세션ID}.jsonl` + `{세션ID}.metrics.json` + `{세션ID}.progress.json`(보낸 위치). 마무리 전송 성공 시 함께 삭제
- 세션당 기록 상한은 없다. 전송 워커는 진행 위치 뒤에 새로 쌓인 줄만 읽어 보내므로 세션이 길어도 한 번 전송 비용은 그 사이 쌓인 양에 비례한다.
- 한 파트는 최대 20,000건 또는 항목 JSON 4MB(압축 전)로, 서버 본문 상한(기본 5MB gzip)을 넘지 않는다. 밀린 양이 많으면 여러 파트로 연달아 보낸다.
- 통신 실패는 진행 위치를 남겨 다음 주기(종료 후라면 다음 기동)에 이어 보낸다. 서버가 400·413으로 거부한 파일은 재시도하지 않고 `.corrupt`로 격리한다.
- 파일 기록은 메인 스레드가 아닌 전용 워커 스레드가 담당한다. Update는 신호만 보낸다.
- 대상 플랫폼: Windows 스탠드얼론(에디터 포함). WebGL은 스레드·동기 HTTP 제약으로 미지원

## 수신 서버 · 분석 서버 실행

수신 서버(`server/`, 공통)와 게임별 분석 서버(별도 저장소)는 따로 실행한다. 분석 서버는 수신 서버의 내보내기 API를 주기적으로 읽어 세션을 자기 미러로 복사한다.

```bash
cd server
dotnet run            # 수신 서버 http://0.0.0.0:5000, 데이터는 server/data/

cd <분석 서버 저장소>   # 게임별 분석 서버는 별도 저장소에서 받는다
dotnet run            # 분석 서버 http://0.0.0.0:5001, 미러는 저장소의 data/
```

수신 서버 자세한 내용은 `server/README.md`, 분석 서버는 해당 저장소의 README를 본다.

### 프로젝트 키 발급과 전달

새 프로젝트는 수신 서버 PC에서 `tools/project-keys.ps1`로 업로드 키와 프로젝트 열람 키를 함께 발급한다. 계획만 보려면 `-Apply`를 뺀다.

```powershell
.\tools\project-keys.ps1 -Name sample_game -Apply             # 없는 키만 만든다. 기존 업로드 키는 유지
.\tools\project-keys.ps1 -Name sample_game -RotateRead -Apply # 열람 키 재발급(예전 열람 키는 막힘)
```

결과는 `<SECRETS_DIR>\<프로젝트이름>.txt` 한 파일이다. 주소, `UPLOAD_KEY`(빌드·에디터 환경 변수), `READ_KEY`(GM 툴 입력), 환경 변수 설정 명령이 들어 있으니 이 파일을 프로젝트 담당자에게 그대로 전달한다. 운영자 PC로 가져올 때는 다음처럼 받는다(키가 터미널에 찍히지 않는다).

```bash
ssh -i ~/.ssh/<키파일> <OPERATOR_USER>@<LOG_SERVER_HOST> 'cat <SECRETS_DIR>/<프로젝트이름>.txt' > <프로젝트이름>-logkit.txt
```

설정은 `server/appsettings.json`:

| 키 | 기본값 | 설명 |
| --- | --- | --- |
| Urls | `http://0.0.0.0:5000` | 대기 주소 |
| ApiKey | (비움 — 비어 있으면 /api 전체 401 거부; 다른 키와 중복 시 기동 거부; 기존 공유 키 운영 배포본은 업그레이드 전 키 교체 필요) | 관리 키. 삭제·복원 등 변경 호출에 쓴다 |
| ReadApiKey · UploadApiKey | (비움) | 열람 키(GM 툴·분석 서버)와 업로드 키. 비우면 ApiKey를 쓴다 |
| Projects | `{}` | 프로젝트 이름 → 업로드 키. 예: `{"sample_game": "<키>", "project_b": "<키>"}`. 이 키로 올라온 로그는 해당 프로젝트 라벨을 받는다 |
| ProjectReadKeys | `{}` | 프로젝트 이름 → 프로젝트 열람 키. GM 툴에서 그 프로젝트만 보인다(삭제 불가) |
| DataPath | `data` | CSV·raw 저장 위치(프로세스 작업 디렉터리 기준, 절대 경로 권장) |
| MaxBodyBytes | 5242880 | gzip 본문 상한(초과 413) |
| MaxDecompressedBytes | 67108864 | 압축 해제 상한(64 MiB). 넘으면 202 응답 뒤 비동기로 `data/inbox/failed/`에 격리 |
| MaxInboxBytes | 536870912 | 수신함 총 대기 용량 상한(512 MiB, 0 이하 무제한). 넘으면 503 반환 |
| UploadRateLimitPerMinute | 600 | 업로드 분당 요청 제한(0 이하 무제한). 초과 시 429 반환 |
| KeepRawJsonl / RawRetentionDays | true / 90 | 원문 보존 여부와 기간 |
| InboxProcessIntervalSeconds | 2 | 업로드가 오면 이만큼 더 기다렸다가 그사이 도착분까지 한 번에 처리 |

### 열람 — 대시보드와 API

`http://서버주소/`를 열면 GM툴 형태의 열람 화면이 나온다(API 키 입력 필요). 월별 세션 목록, 레벨·카테고리·텍스트 검색, 항목 펼치기(메시지·데이터·스택), CSV/raw 내려받기, 세션·월 삭제를 지원한다. 버전·총기·가설·리플레이 통계는 게임별 분석 서버(별도 저장소)에서 본다. 같은 기능은 전부 API로도 제공한다:

| 엔드포인트 | 인증 | 설명 |
| --- | --- | --- |
| `POST /api/logs` | 필요 | 업로드. 수신함에 저장 후 202 `{"queued":true}`. 처리는 백그라운드에서 몰아서 한다 |
| `GET /health` | 불필요 | `ok` |
| `GET /dashboard` | 불필요 | 열람 대시보드(`/` 리디렉션) |
| `GET /api/export/index` | 필요 | 분석 서버용 세션 목록(ID·마지막 변경 시각) |
| `GET /api/export/sessions/{id}/csv` · `/meta` · `/metrics` | 필요 | 분석 서버용 세션 파일 내려받기 |
| `GET /api/months` | 필요 | 월 목록 + 월별 집계 |
| `GET /api/sessions?month=` | 필요 | 세션 목록(`q`, `onlyIssues`, `sort`) |
| `GET /api/sessions/{id}` | 필요 | 세션 상세(`levels`, `category`, `scene`, `q`, `offset`, `limit`) |
| `GET /api/sessions/{id}/csv` · `/raw` | 필요 | 세션 CSV · 수신 원문 내려받기 |
| `DELETE /api/sessions/{id}` · `/api/months/{yyyy-MM}` | 필요 | 세션 삭제 · 월 전체 삭제 |
| `GET /api/summary/{yyyy-MM}.csv` | 필요 | 월별 요약 CSV 다운로드 |
| `GET /api/downloads/months/{yyyy-MM}.csv` · `.zip?format=csv\|raw` | 필요 | 월 전체 통합 CSV · 세션별 CSV/원문 ZIP 일괄 다운로드(`excludeEditor=true` 지원, 진행률 메타 헤더 `X-LogKit-*` 포함) |
| `GET /api/downloads/sessions.csv` · `.zip?ids=...&format=csv\|raw` | 필요 | 체크박스로 선택한 세션들의 통합 CSV · CSV/원문 ZIP 일괄 다운로드(열람 키·프로젝트 범위 준수) |

```bash
# 요약 열람
curl -H "X-Api-Key: $LOGKIT_READ_KEY" http://localhost:5000/api/summary/2026-10.csv

# 오류·예외만 검색
curl -H "X-Api-Key: $LOGKIT_READ_KEY" \
  "http://localhost:5000/api/sessions/s1234abcd-2026101401?levels=Error,Exception&q=%EB%B3%B4%EC%8A%A4"
```

### 다른 PC에 상시 배포

1. `dotnet publish -c Release -o publish` 후 `publish/`를 대상 PC의 설치 디렉터리(`<INSTALL_DIR>`)로 복사.
2. `appsettings.json`의 `DataPath`를 절대 경로로 지정(작업 디렉터리 의존 제거).
3. 자동시작: 시작 레지스트리(HKCU Run) 또는 예약 작업으로 `launch.vbs`(숨김 실행 런처, `server/deploy/` 참고)를 실행. `server/deploy/logserver-autostart.reg`를 직접 쓸 때는 경로를 `<INSTALL_DIR>\\launch.vbs`처럼 역슬래시를 두 번 써서 적는다.
4. 방화벽: 포트 5000 인바운드 허용 규칙 추가. **exe 최초 실행 시 Windows가 만드는 프로그램 단위 차단 규칙이 포트 허용보다 우선하므로, 접속이 안 되면 차단 규칙(LogServer) 존재 여부를 먼저 확인하고 제거한다.**

## 유의사항

- 스택트레이스에 로컬 사용자명이 포함될 수 있다. 외부 공개 서버라면 HTTPS + 키 관리를 강화한다.
- `package.json`의 이름(`com.team.logkit`)과 GitHub 저장소 주소는 팀 상황에 맞게 바꿔 쓴다.
