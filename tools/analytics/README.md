# 분석 서버 프로비저닝

새 게임 프로젝트의 분석 서버를 등록하고 배포합니다. 수신 서버(`<INGEST_DIR>`)와 같은 주소에서 포트만 나눕니다.
`new-project.ps1`과 `tools\project-keys.ps1` 모두 **기본은 드라이런**이며 `-Apply`를 붙여야 실제로 반영됩니다.

## 사용법

```powershell
# 계획만 출력(파일·락·ACL·프로세스·방화벽 변경 없음)
.\new-project.ps1 -Name sample-game

# 실제 생성·등록·배포·검증
.\new-project.ps1 -Name sample-game -Apply

# 수신 서버에 이미 등록된 키를 그대로 재사용(키가 없으면 실패)
.\new-project.ps1 -Name sample-game -ReuseExistingKeys -Apply

# 등록된 프로젝트의 hand-off 파일만 키 변경 없이 다시 씀(드라이런은 무변경)
.\new-project.ps1 -Name sample-game -RefreshSecrets
.\new-project.ps1 -Name sample-game -RefreshSecrets -Apply
```

- 이름: 소문자·숫자·`_`·`-`, 32자 이내. 수신 서버 `Projects`의 키와 같아야 합니다.
- 포트: `IngestPort + 1`부터 시작해 등록부에 없고 현재 청취 중도 아닌 **가장 작은 빈 포트**를 고릅니다.
  예) 수신 포트 5000, 등록부에 5001·5003 → 5002 선택.
- `-ReuseExistingKeys`: 수신 서버 `Projects`·`ProjectReadKeys`에 이미 있는 키를 유지합니다. 이 플래그 없이
  이미 등록된 프로젝트가 있으면 실패시키며, 재사용 시에도 전역 키·다른 프로젝트 키와의 충돌은 검사합니다.
- `-RefreshSecrets`: 등록부에 등록된 프로젝트의 hand-off 파일만, 검증된 `ANALYTICS_KEY`·`UPLOAD_KEY`·`READ_KEY`를
  그대로 유지하며 다시 씁니다. 파일이 없거나 키가 수신 서버 설정·배포 설정과 불일치하면 거부합니다.
  `-Apply` 없이는 아무것도 쓰지 않습니다.

## 운영 설정(-OpsConfig)

두 스크립트의 공통 설정은 JSON 한 곳에서 관리합니다. `-OpsConfig`로 명시하지 않으면 **`tools\ops.local.json`**을
읽고, 우선순위는 **명시 인자(파라미터) > 로컬 JSON > 내장 기본값**입니다.
로컬 설정 파일과 등록부·비밀 폴더는 저장소 밖에(Git 제외로) 보관합니다.

```json
{
  "IngestDir": "<INGEST_DIR>",
  "IngestPort": 5000,
  "IngestHost": "logkit.example.internal",
  "IngestTask": "LogKit-Ingest",
  "SecretsDir": "<SECRETS_DIR>",
  "Template": "<REPOS_ROOT>\\logkit-analytics-template",
  "ReposRoot": "<REPOS_ROOT>",
  "DeployRoot": "<DEPLOY_ROOT>",
  "RegistryPath": "<REGISTRY_PATH>",
  "StopHook": "<INSTALL_DIR>\\tools\\Stop-LogKitConsole.ps1"
}
```

내장 기본값은 `IngestPort`(5000)와 `StopHook`(`tools\Stop-LogKitConsole.ps1`)뿐이고, 나머지는 기본값이 없어
로컬 JSON이나 파라미터로 반드시 주어야 합니다(사내 IP·절대경로 기본값 없음).

## 하는 일(-Apply 기준)

1. 템플릿(`logkit-analytics-template`, 코어 포함)을 `<REPOS_ROOT>\logkit-analytics-<이름>`으로 복제합니다.
2. 분석 페이지 키(`ANALYTICS_KEY`)를 새로 만들고, 프로젝트 업로드·열람 키는 `-ReuseExistingKeys` 여부에 따라
   재사용하거나 새로 만듭니다(모든 키는 전역 키·다른 프로젝트 키와 중복 없음을 확인).
3. 분석 서버를 `<DEPLOY_ROOT>\<이름>`에 게시하고 설정(분석 키, `IngestApiKey` = 프로젝트 열람 키, 프로젝트명,
   GM 툴 링크)과 숨김 실행 `launch.vbs`를 씁니다.
4. 프로젝트 업로드 키·열람 키를 수신 서버 `Projects`·`ProjectReadKeys`에 등록하고 정상 종료 후 재시작합니다
   (수신 설정에 변화가 있을 때만 — 재사용이면 현행 유지). 먼저 `appsettings.json` 백업을 만들고, `-IngestTask`에
   지정한 예약 작업이 없으면 `<INGEST_DIR>\launch.vbs`로 띄웁니다.
5. 분석 서버를 띄우고 검증합니다: ① 수신 서버 `/health` 정상 ② 분석 서버 `/health` 정상 ③ 미러 동기화
   (`/api/mirror/status` ok, 분석 서버 키 인증) ④ 키 없는 요청은 401 ⑤ 방화벽 규칙(`netsh`로
   `LogKit Analytics <이름>` 추가, 이미 같은 이름 규칙이 있으면 `(TCP <포트>)` 규칙 시도, 둘 다 있으면 유지) ⑥ hand-off
   파일·등록부 기록 후 리포지토리 커밋(푸시 없음).
6. 키는 hand-off 파일 `<SECRETS_DIR>\<이름>.txt`에 씁니다. 이 파일을 프로젝트 담당자에게 전달합니다
   (게임 빌드 `UPLOAD_KEY`, GM 툴 `READ_KEY`, 분석 페이지 `ANALYTICS_KEY`). 저장소에는 키를 넣지 않습니다.
   분석 서버 없이 키만 필요하면 `tools\project-keys.ps1`을 씁니다.

## 안전장치(실제 코드 동작)

- **드라이런 기본**: `-Apply` 없이는 파일·락·ACL·프로세스·방화벽을 하나도 건드리지 않고 계획만 출력합니다.
- **배타 락**: `-Apply` 경로 전체는 `<INGEST_DIR>\.logkit-ops.lock` 배타 락 안에서 돌고, 시작 전에
  설정·등록부를 락 안에서 다시 읽어 계획과 실체의 어긋남(TOCTOU)을 막습니다.
- **원자 쓰기**: 모든 텍스트 쓰기는 임시 파일 후 교체(UTF-8 BOM 없음)이며, 깨진 임시 파일은 남기지 않습니다.
- **NTFS ACL**: 비밀 폴더·hand-off 파일·배포 설정은 상속을 차단하고 현재 사용자와 SYSTEM, Administrators만
  접근할 수 있게 좁힙니다(Everyone 등 광범위 ACE 제거, 적용 후 재읽어 검증).
- **백업**: 바꾸는 파일(`appsettings.json`, hand-off 파일)은 `.bak-<시각>` 백업을 만들고 최근 5개만 유지합니다.
  롤백은 이 백업에서 바이트 단위로 되돌립니다.
- **정상 종료**: 수신·분석 서버 정지는 `tools\Stop-LogKitConsole.ps1`(전용 콘솔에 Ctrl+C, 실행 파일과
  콘솔 소유 검증 후 전송, 공유 콘솔이면 거부)를 쓰고, 사이트별로는 `-StopHook`/`StopHook` 설정으로 자체 훅을
  쓸 수 있습니다. PID의 실행 파일이 기대와 다르면 **강제 종료하지 않고 오류로 거부**합니다.
- **롤백(역순)**: 검증이나 `netsh` 등에서 실패하면 대장(ledger)에 기록된 범위만 역순으로 되돌립니다 —
  등록부/hand-off 파일 되돌리기 → 방화벽 규칙 삭제(이번 실행에서 추가한 규칙만) → 분석 서버 정상 종료 →
  수신 서버 `appsettings.json` 백업 복원 및 원래 실행/정지 상태 복원 → 배포 폴더 삭제 → 리포지토리 폴더 삭제.
  실패 문구에는 복구 내역이 붙고, 키 값은 `[REDACTED]`로 마스킹됩니다.

## 키 교체(`tools\project-keys.ps1 -RotateRead`)

`-RotateRead -Apply`는 프로젝트 열람 키만 새로 바꿉니다. 이 프로젝트에 연결된 분석 서버가 있으면
`appsettings.json`의 `IngestApiKey`를 hand-off 파일의 새 `READ_KEY`와 동기화하고 분석 서버를 재시작해야 합니다.
스크립트는 등록부·배포 폴더·hand-off 파일에서 연결된 분석 서버를 감지해 조치 필요 메시지를 출력합니다.

## 등록부

`<REGISTRY_PATH>`(예: `analytics-registry.json`)는 프로젝트마다 이름, 포트, 저장소, 배포 폴더, 비밀 파일
위치, 생성 시각을 기록합니다. 새 포트는 여기서 정합니다. 이 파일도 저장소 밖에 보관합니다.

## 주의

- 수신 서버 재시작 동안 업로드가 잠깐 끊깁니다(클라이언트는 재시도).
- 검증 단계에서 실패하면 수신 서버 설정 백업(`appsettings.json.bak-<시각>`)으로 바이트 단위로 되돌립니다.
- 키는 채팅이나 저장소에 옮기지 않습니다. 필요하면 비밀 파일을 직접 엽니다.
