namespace LogServer;

/// <summary>
/// 브라우저 로그 열람 대시보드(GM툴)의 단일 페이지 HTML.
/// 외부 자산 없이 vanilla JS로 동작하며 조회·검색·삭제 API를 호출한다. API 키는 localStorage에 보관한다.
/// </summary>
public static class DashboardPage
// 차트 색 기준: PageCommon.SERIES / var(--series)
{
    /// <summary>대시보드 페이지 전체 HTML.</summary>
    public const string Html = """
<!doctype html>
<html lang="ko">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>LogKit GM</title>
<style>
:root {
  --bg: #0f1115; --panel: #1a1d24; --border: #2a2e37; --text: #e6edf3;
  --muted: #8b949e; --accent: #4f8cff; --ok: #3fb950; --warn: #d29922;
  --err: #f85149; --exc: #bc8cff;
}
* { box-sizing: border-box; }
body { margin: 0; background: var(--bg); color: var(--text);
  font: 13px/1.5 "Segoe UI", "Malgun Gothic", sans-serif; }
header { display: flex; align-items: center; gap: 12px; padding: 10px 16px;
  background: var(--panel); border-bottom: 1px solid var(--border); position: sticky; top: 0; z-index: 5; }
.brand { font-weight: 700; font-size: 15px; letter-spacing: 1px; }
.brand span { color: var(--accent); font-size: 11px; margin-left: 6px; }
.status { color: var(--muted); font-size: 12px; }
.status.ok { color: var(--ok); }
.status.err { color: var(--err); }
.spacer { flex: 1; }
.keybox { display: flex; gap: 6px; }
input, select, button {
  background: var(--bg); color: var(--text); border: 1px solid var(--border);
  border-radius: 6px; padding: 5px 8px; font: inherit;
}
input:focus, select:focus { outline: 1px solid var(--accent); }
button { cursor: pointer; }
button:hover:not(:disabled) { border-color: var(--accent); }
button:disabled { opacity: .45; cursor: not-allowed; }
button.danger:hover:not(:disabled) { border-color: var(--err); color: var(--err); }
main { max-width: 1400px; margin: 0 auto; padding: 14px 16px; display: flex; flex-direction: column; gap: 14px; }
.card { background: var(--panel); border: 1px solid var(--border); border-radius: 8px; padding: 12px; }
.dlbox { position: sticky; top: 52px; z-index: 4; box-shadow: 0 6px 18px rgba(0, 0, 0, .35); border-left: 4px solid var(--accent); }
.dlbox.ok { border-color: var(--ok); }
.dlbox.err { border-color: var(--err); }
.dlbox.cancel { border-color: var(--warn); }
.dlhead { display: flex; align-items: center; gap: 8px; flex-wrap: wrap; }
.dlbadge { border-radius: 4px; font-size: 11px; font-weight: 700; padding: 2px 7px; letter-spacing: .3px; }
.dlbadge.busy { background: rgba(79, 140, 255, .2); color: var(--accent); }
.dlbadge.ok { background: rgba(63, 185, 80, .2); color: var(--ok); }
.dlbadge.err { background: rgba(248, 81, 73, .2); color: var(--err); }
.dlbadge.cancel { background: rgba(210, 153, 34, .2); color: var(--warn); }
.dlmeta { color: var(--muted); font-size: 12px; font-variant-numeric: tabular-nums; }
.dlbar { position: relative; height: 6px; margin-top: 8px; background: var(--bg); border: 1px solid var(--border); border-radius: 99px; overflow: hidden; }
.dlfill { height: 100%; width: 0%; background: var(--accent); transition: width .15s linear; border-radius: 99px; }
.dlbox.ok .dlfill { background: var(--ok); }
.dlbox.err .dlfill { background: var(--err); }
.dlbox.cancel .dlfill { background: var(--warn); }
.dlfill.indet { width: 35% !important; position: absolute; left: 0; animation: dlslide 1.2s ease-in-out infinite; }
@keyframes dlslide { 0% { transform: translateX(-110%); } 100% { transform: translateX(310%); } }
.dlhist { margin-top: 10px; border-top: 1px solid var(--border); padding-top: 8px; max-height: 180px; overflow: auto; }
.dlhist-item { display: flex; align-items: center; gap: 8px; padding: 3px 0; font-size: 12px; border-bottom: 1px solid rgba(42, 46, 55, .5); flex-wrap: wrap; }
.dlhist-item:last-child { border-bottom: 0; }
.selbar { padding: 8px 10px; background: var(--bg); border: 1px solid var(--border); border-radius: 6px; }
.selbar.has-sel { border-color: rgba(79, 140, 255, .6); background: rgba(79, 140, 255, .07); }
.selinfo { font-size: 12px; color: var(--muted); }
.selbar.has-sel .selinfo { color: var(--text); font-weight: 600; }
th.selcol, td.selcol { width: 32px; text-align: center; padding: 5px 6px; }
tbody tr.checked { background: rgba(79, 140, 255, .08); }
tbody tr.sel { background: rgba(79, 140, 255, .16); }
.row { display: flex; align-items: center; gap: 8px; flex-wrap: wrap; margin-bottom: 8px; }
.row:last-child { margin-bottom: 0; }
.muted { color: var(--muted); }
.stats { display: flex; gap: 14px; flex-wrap: wrap; color: var(--muted); font-size: 12px; margin-bottom: 8px; }
.stats b { color: var(--text); font-weight: 600; }
.w { color: var(--warn); } .e { color: var(--err); } .x { color: var(--exc); }
td.w, td.e, td.x { font-variant-numeric: tabular-nums; }
.chk { display: flex; align-items: center; gap: 4px; color: var(--muted); user-select: none; }
.tablewrap { overflow: auto; max-height: 60vh; border: 1px solid var(--border); border-radius: 6px; }
table { border-collapse: collapse; width: 100%; }
th, td { padding: 5px 10px; text-align: left; border-bottom: 1px solid var(--border);
  white-space: nowrap; font-size: 12.5px; }
th { position: sticky; top: 0; background: var(--panel); color: var(--muted); font-weight: 600; z-index: 1; }
tbody tr.click { cursor: pointer; }
tbody tr.click:hover { background: var(--panel); }
tbody tr.sel { background: rgba(79, 140, 255, .12); }
td.msg { white-space: normal; max-width: 560px; overflow: hidden; text-overflow: ellipsis; }
td.id { color: var(--muted); font-family: Consolas, monospace; font-size: 12px; }
.lv { display: inline-block; min-width: 58px; text-align: center; border-radius: 4px;
  font-size: 11px; font-weight: 600; padding: 1px 6px; }
.lv.info { background: rgba(139, 148, 158, .15); color: var(--muted); }
.lv.warning { background: rgba(210, 153, 34, .15); color: var(--warn); }
.lv.error, .lv.assert { background: rgba(248, 81, 73, .15); color: var(--err); }
.lv.exception { background: rgba(188, 140, 255, .15); color: var(--exc); }
.badge { border-radius: 4px; font-size: 11px; padding: 1px 6px; }
.badge.ok { background: rgba(63, 185, 80, .15); color: var(--ok); }
.badge.crash { background: rgba(248, 81, 73, .15); color: var(--err); }
.badge.ed { background: var(--panel); color: var(--accent); }
tr.xrow td { background: var(--bg); white-space: normal; }
tr.xrow pre { margin: 4px 0; padding: 8px; background: var(--panel); border: 1px solid var(--border);
  border-radius: 6px; overflow: auto; max-height: 260px; font: 11.5px/1.5 Consolas, monospace; white-space: pre-wrap; }
.xlabel { color: var(--muted); font-size: 11px; display: block; margin-top: 6px; }
.chip { display: inline-block; background: var(--bg); border: 1px solid var(--border); border-radius: 12px;
  padding: 2px 10px; margin: 2px 4px 2px 0; font-size: 12px; color: var(--muted); }
.chip b { color: var(--text); font-weight: 600; }
.chip.rate { border-color: var(--accent); }
.chip.rate b { color: var(--accent); }
.empty { padding: 18px; text-align: center; color: var(--muted); }
h2 { font-size: 14px; margin: 0; font-family: Consolas, monospace; }
nav { display: flex; align-items: center; gap: 8px; }
nav.pages { gap: 12px; font-size: 12px; }
nav.pages a { color: var(--muted); text-decoration: none; }
nav.pages a:hover { color: var(--accent); }
nav.pages b { color: var(--text); font-weight: 600; }
</style>
</head>
<body>
<header>
  <div class="brand">LOGKIT<span>GM TOOL</span></div>
  <nav class="pages">
    <b>GM 툴(세션별 로그)</b>
  </nav>
  <div id="status" class="status">API 키를 입력하고 연결하세요.</div>
  <span class="spacer"></span>
  <div class="keybox">
    <input id="key" type="password" placeholder="API 키" style="width:180px">
    <button id="connect">연결</button>
  </div>
</header>
<main>
  <section class="card dlbox" id="dlbox" hidden aria-live="polite">
    <div class="dlhead">
      <span id="dlbadge" class="dlbadge busy">추출 중</span>
      <b id="dltitle"></b>
      <span id="dlmeta" class="dlmeta"></span>
      <span class="spacer"></span>
      <button id="dlhistbtn" hidden>추출 이력 <span id="dlhistcount" class="muted"></span></button>
      <button id="dlcancel" class="danger" hidden>취소</button>
      <button id="dlhide" hidden>닫기</button>
    </div>
    <div class="dlbar"><div id="dlfill" class="dlfill"></div></div>
    <div id="dlhist" class="dlhist" hidden></div>
  </section>

  <section class="card">
    <div class="row">
      <select id="project" style="min-width:120px" title="프로젝트"></select>
      <select id="month" style="min-width:170px"></select>
      <button id="refresh">새로고침</button>
      <label class="chk" title="월 일괄 다운로드에서 Unity 에디터 세션을 제외합니다"><input type="checkbox" id="dlexcludeeditor"> 에디터 제외</label>
      <button id="dlmonthcsv">이 달 통합 CSV</button>
      <button id="dlmonthzipcsv">이 달 전체 CSV ZIP</button>
      <button id="dlmonthzipraw">이 달 전체 RAW ZIP</button>
      <span class="spacer"></span>
      <button id="trashtoggle">휴지통 <span id="trashcount" class="muted"></span></button>
      <button id="delmonth" class="danger">이 달 전체 삭제</button>
    </div>
    <div id="monthstats" class="stats"></div>
    <div id="monthmetrics" class="row"></div>
  </section>

  <section class="card">
    <div class="row">
      <select id="sver" style="min-width:140px"><option value="">모든 버전</option></select>
      <input id="sq" placeholder="세션 검색 (ID · 플랫폼 · 버전)" style="width:240px">
      <label class="chk"><input type="checkbox" id="sonly"> 문제 세션만</label>
      <select id="ssort">
        <option value="date">최신 시작순</option>
        <option value="errors">오류 많은순</option>
        <option value="total">로그 많은순</option>
      </select>
      <span id="scount" class="muted"></span>
    </div>
    <div class="row selbar" id="selbar">
      <span id="selinfo" class="selinfo">체크박스로 원하는 세션을 선택해 내려받을 수 있습니다 (Shift+클릭 범위 선택)</span>
      <button id="dlselcsv" disabled>선택 통합 CSV</button>
      <button id="dlselzipcsv" disabled>선택 CSV ZIP</button>
      <button id="dlselzipraw" disabled>선택 RAW ZIP</button>
      <span class="spacer"></span>
      <button id="selnoeditor" title="현재 표시된 목록에서 에디터 세션을 제외한 모든 세션을 선택합니다">에디터 제외 선택</button>
      <button id="selclear" disabled>선택 해제</button>
    </div>
    <div class="tablewrap">
      <table>
        <thead><tr><th class="selcol"><input type="checkbox" id="sall" title="현재 목록 전체 선택/해제"></th><th>시작(로컬)</th><th>종료(로컬)</th><th>플랫폼</th><th>버전</th><th>지속</th><th>로그</th><th>경고</th><th>오류</th><th>예외</th><th>상태</th><th>세션 ID</th></tr></thead>
        <tbody id="sbody"></tbody>
      </table>
      <div id="sempty" class="empty" hidden>해당 월에 세션이 없습니다.</div>
    </div>
  </section>

  <section class="card" id="trash" hidden>
    <div class="row">
      <h2>휴지통</h2>
      <span id="trashinfo" class="muted"></span>
      <span class="spacer"></span>
      <button id="trashempty" class="danger">휴지통 비우기</button>
      <button id="trashclose">닫기</button>
    </div>
    <div class="tablewrap">
      <table>
        <thead><tr><th>삭제(로컬)</th><th>자동 삭제 예정</th><th>시작(로컬)</th><th>플랫폼</th><th>버전</th><th>로그</th><th>세션 ID</th><th></th></tr></thead>
        <tbody id="trashbody"></tbody>
      </table>
      <div id="trashnone" class="empty" hidden>휴지통이 비어 있습니다.</div>
    </div>
  </section>

  <section class="card" id="detail" hidden>
    <div class="row">
      <h2 id="dsid"></h2>
      <span class="spacer"></span>
      <button id="dcsv">CSV 내려받기</button>
      <button id="draw">RAW 내려받기</button>
      <button id="ddel" class="danger">세션 삭제</button>
      <button id="dclose">닫기</button>
    </div>
    <div id="dmeta" class="stats"></div>
    <div id="dmetrics"></div>
    <div class="row">
      <label class="chk"><input type="checkbox" id="lv-Info" checked> Info</label>
      <label class="chk"><input type="checkbox" id="lv-Warning" checked> Warning</label>
      <label class="chk"><input type="checkbox" id="lv-Error" checked> Error</label>
      <label class="chk"><input type="checkbox" id="lv-Assert" checked> Assert</label>
      <label class="chk"><input type="checkbox" id="lv-Exception" checked> Exception</label>
      <input id="dcat" placeholder="카테고리" style="width:110px">
      <input id="dscene" placeholder="씬" style="width:110px">
      <input id="dq" placeholder="메시지 · 데이터 · 스택 검색" style="width:200px">
      <button id="dapply">조회</button>
      <span class="spacer"></span>
      <nav>
        <button id="dprev">◀</button>
        <span id="dpos" class="muted"></span>
        <button id="dnext">▶</button>
      </nav>
    </div>
    <div class="tablewrap">
      <table>
        <thead><tr><th>시각(로컬)</th><th>레벨</th><th>카테고리</th><th>씬</th><th style="width:50%">메시지</th></tr></thead>
        <tbody id="ebody"></tbody>
      </table>
      <div id="eempty" class="empty" hidden>조건에 맞는 항목이 없습니다.</div>
    </div>
  </section>
</main>
<script>
"use strict";
const $ = (id) => document.getElementById(id);
const KEY_STORE = "logkit.key";
const VER_STORE = "logkit.sessions.version";
const LIMIT = 500;
const PROJECT_STORE = "logkit.gm.project";
const DL_EXCLUDE_EDITOR_STORE = "logkit.dl.excludeEditor";
const state = { month: null, session: null, offset: 0, matched: 0, version: "", project: "" };
const selectedIds = new Set();
const sessionIndex = new Map();
let visibleSessions = [];
let lastCheckedIndex = -1;
let activeDownload = null;
const dlHistory = [];
// 서버가 알려 주는 권한과 휴지통 보관 정책. 기본값은 "수정 가능 · 7일 보관".
let canMutate = true;
let trashRetentionDays = 7;
// 늦게 도착한 응답이 최신 선택을 덮어쓰지 않도록 요청마다 증가시키는 순번
let loadSeq = 0;
let monthSeq = 0;
let detailSeq = 0;
try { state.version = localStorage.getItem(VER_STORE) || ""; } catch (_) {}
try { state.project = localStorage.getItem(PROJECT_STORE) || ""; } catch (_) {}
try { $("dlexcludeeditor").checked = localStorage.getItem(DL_EXCLUDE_EDITOR_STORE) === "1"; } catch (_) {}

function esc(s) {
  return String(s ?? "").replace(/[&<>"']/g, (c) =>
    ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));
}
function getKey() { return localStorage.getItem(KEY_STORE) || ""; }
function setStatus(text, isErr, isOk) {
  const el = $("status");
  el.textContent = text;
  el.className = isErr ? "status err" : (isOk ? "status ok" : "status");
}
function showError(err) { setStatus(String((err && err.message) || err), true); }
function fmtBytes(bytes) {
  bytes = Number(bytes) || 0;
  if (bytes < 1024) return bytes + " B";
  if (bytes < 1024 * 1024) return (bytes / 1024).toFixed(1) + " KB";
  if (bytes < 1024 * 1024 * 1024) return (bytes / (1024 * 1024)).toFixed(2) + " MB";
  return (bytes / (1024 * 1024 * 1024)).toFixed(2) + " GB";
}
function fmtElapsed(ms) {
  const s = Math.max(0, ms / 1000);
  return s < 60 ? s.toFixed(1) + "초" : Math.floor(s / 60) + "분 " + Math.round(s % 60) + "초";
}
function nowClock() {
  return new Date().toLocaleTimeString("sv-SE");
}
const DL_BUTTON_IDS = ["dlmonthcsv", "dlmonthzipcsv", "dlmonthzipraw", "dlselcsv", "dlselzipcsv", "dlselzipraw", "dcsv", "draw"];
function setDownloadButtonsBusy(busy) {
  for (const id of DL_BUTTON_IDS) {
    const btn = $(id);
    if (!btn) continue;
    if (busy) {
      btn.disabled = true;
    } else if (id.startsWith("dlsel")) {
      btn.disabled = selectedIds.size === 0;
    } else {
      btn.disabled = false;
    }
  }
}
function setDlBanner(kind, badgeText, title, meta, pct, indet) {
  const box = $("dlbox");
  box.hidden = false;
  box.className = "card dlbox " + kind;
  const badge = $("dlbadge");
  badge.className = "dlbadge " + kind;
  badge.textContent = badgeText;
  $("dltitle").textContent = title;
  $("dlmeta").textContent = meta;
  const fill = $("dlfill");
  fill.className = indet ? "dlfill indet" : "dlfill";
  fill.style.width = indet ? "" : (Math.max(0, Math.min(100, pct || 0)) + "%");
  $("dlcancel").hidden = kind !== "busy";
  $("dlhide").hidden = kind === "busy";
}
function pushDlHistory(kind, badgeText, name, detail) {
  dlHistory.unshift({ time: nowClock(), kind, badgeText, name, detail });
  if (dlHistory.length > 10) dlHistory.length = 10;
  $("dlhistbtn").hidden = dlHistory.length === 0;
  $("dlhistcount").textContent = "(" + dlHistory.length + ")";
  renderDlHistory();
}
function renderDlHistory() {
  const el = $("dlhist");
  el.innerHTML = dlHistory.map((h) =>
    '<div class="dlhist-item">' +
    '<span class="muted">' + esc(h.time) + "</span>" +
    '<span class="dlbadge ' + esc(h.kind) + '">' + esc(h.badgeText) + "</span>" +
    "<b>" + esc(h.name) + "</b>" +
    '<span class="muted">' + esc(h.detail) + "</span></div>"
  ).join("");
}
async function readHttpErrorDetail(res) {
  try {
    const raw = (await res.text()).trim();
    if (!raw) return "";
    try {
      const parsed = JSON.parse(raw);
      if (parsed && parsed.error) return String(parsed.error);
    } catch (_) {}
    return raw.slice(0, 140);
  } catch (_) {
    return "";
  }
}
function describeHttpFailure(status, detail) {
  if (status === 401) return "인증 실패 (HTTP 401) — API 키를 확인하세요";
  if (status === 403) return "권한 부족 (HTTP 403) — 열람 권한이 있는 키가 필요합니다";
  if (status === 404) return "내려받을 로그가 없습니다 (HTTP 404)" + (detail ? " · " + detail : "");
  if (status === 400) return "잘못된 요청 (HTTP 400)" + (detail ? " · " + detail : "");
  return "다운로드 실패 (HTTP " + status + ")" + (detail ? " · " + detail : "");
}
async function api(path, opts = {}) {
  opts.headers = Object.assign({ "X-Api-Key": getKey() }, opts.headers || {});
  const res = await fetch(path, opts);
  if (res.status === 401) throw new Error("인증 실패 — API 키를 확인하세요");
  if (res.status === 403) throw new Error("권한이 부족합니다 (읽기 전용 키이거나 업로드 키입니다)");
  if (!res.ok) throw new Error("HTTP " + res.status + " " + (await res.text()).slice(0, 120));
  return res;
}
function toLocal(ts) {
  const m = String(ts || "").match(/^(\d{4})-(\d{2})-(\d{2})[T ](\d{2}):(\d{2}):(\d{2})(?:\.(\d+))?/);
  if (!m) return String(ts || "");
  const ms = m[7] ? Number(m[7].padEnd(3, "0").slice(0, 3)) : 0;
  const d = new Date(Date.UTC(+m[1], +m[2] - 1, +m[3], +m[4], +m[5], +m[6], ms));
  return isNaN(d) ? String(ts) : d.toLocaleString("sv-SE");
}
// 종료 시각 = 시작 + 지속 시간. short가 true면 시작과 같은 날일 때 시각만 보인다.
function endLocal(startTs, sec, short) {
  const start = toLocal(startTs);
  const m = String(startTs || "").match(/^(\d{4})-(\d{2})-(\d{2})[T ](\d{2}):(\d{2}):(\d{2})/);
  if (!m) return "";
  const t = Date.UTC(+m[1], +m[2] - 1, +m[3], +m[4], +m[5], +m[6]) + Math.round((Number(sec) || 0) * 1000);
  const end = new Date(t).toLocaleString("sv-SE");
  return short && end.slice(0, 10) === start.slice(0, 10) ? end.slice(11) : end;
}
function fmtDuration(sec) {
  sec = Number(sec) || 0;
  if (sec < 60) return sec.toFixed(1) + "초";
  const m = Math.floor(sec / 60);
  return m + "분 " + Math.round(sec % 60) + "초";
}
// 다운로드는 URL에 키를 싣지 않는다. 헤더로 인증하고 blob으로 받아 저장한다.
function fileNameFrom(res, fallbackName) {
  const cd = res.headers.get("Content-Disposition") || "";
  const star = cd.match(/filename\*\s*=\s*UTF-8''([^;]+)/i);
  if (star) { try { return decodeURIComponent(star[1].trim()); } catch (_) {} }
  const plain = cd.match(/filename\s*=\s*"?([^";]+)"?/i);
  return plain ? plain[1].trim() : fallbackName;
}
async function downloadFile(url, fallbackName, label) {
  if (activeDownload) {
    setStatus("이미 로그 추출이 진행 중입니다. 완료되거나 취소한 뒤 다시 시도하세요.", true);
    return;
  }
  const title = label || fallbackName;
  const controller = new AbortController();
  const startedAt = performance.now();
  let phase = "서버에서 대상 세션 확인 및 스트림 준비 중…";
  let received = 0;
  let contentLength = 0;
  let sourceBytes = 0;
  let sessionCount = 0;
  let requestedCount = 0;
  let fileCount = 0;
  let compressed = false;
  let downloadName = fallbackName;
  let lastPaint = 0;
  let writable = null;

  const progressText = () => {
    const elapsedMs = performance.now() - startedAt;
    const parts = [];
    if (sessionCount > 0) {
      parts.push(num(sessionCount) + "세션" + (fileCount > 0 && fileCount !== sessionCount ? " (" + num(fileCount) + "파일)" : ""));
    }
    if (received > 0) {
      if (contentLength > 0) {
        const pct = Math.min(100, Math.round((received * 100) / contentLength));
        parts.push(pct + "%");
        parts.push(fmtBytes(received) + " / " + fmtBytes(contentLength));
      } else if (sourceBytes > 0 && !compressed) {
        const pct = Math.min(99, Math.round((received * 100) / sourceBytes));
        parts.push("약 " + pct + "%");
        parts.push(fmtBytes(received) + " / 약 " + fmtBytes(sourceBytes));
      } else if (sourceBytes > 0 && compressed) {
        parts.push(fmtBytes(received) + " 수신 (원본 " + fmtBytes(sourceBytes) + " 압축 중)");
      } else {
        parts.push(fmtBytes(received) + " 수신");
      }
      if (elapsedMs >= 300) {
        parts.push(fmtBytes((received * 1000) / elapsedMs) + "/s");
      }
    } else {
      parts.push(phase);
    }
    parts.push(fmtElapsed(elapsedMs));
    return parts.join(" · ");
  };

  const paintProgress = (force) => {
    const now = performance.now();
    if (!force && now - lastPaint < 120) return;
    lastPaint = now;
    let pct = 0;
    let indet = true;
    if (received > 0 && contentLength > 0) {
      pct = Math.min(100, Math.round((received * 100) / contentLength));
      indet = false;
    } else if (received > 0 && sourceBytes > 0 && !compressed) {
      pct = Math.min(99, Math.round((received * 100) / sourceBytes));
      indet = false;
    }
    const meta = progressText();
    setDlBanner("busy", "추출 중", title, meta, pct, indet);
    setStatus("추출 중 — " + title + " (" + meta + ")");
  };

  activeDownload = { controller, title };
  setDownloadButtonsBusy(true);
  paintProgress(true);
  const ticker = setInterval(() => paintProgress(true), 250);

  try {
    const res = await fetch(url, { headers: { "X-Api-Key": getKey() }, signal: controller.signal });
    if (!res.ok) {
      const detail = await readHttpErrorDetail(res);
      throw new Error(describeHttpFailure(res.status, detail));
    }

    downloadName = fileNameFrom(res, fallbackName);
    contentLength = Number(res.headers.get("Content-Length")) || 0;
    sessionCount = Number(res.headers.get("X-LogKit-Sessions")) || 0;
    requestedCount = Number(res.headers.get("X-LogKit-Requested-Sessions")) || 0;
    fileCount = Number(res.headers.get("X-LogKit-Files")) || 0;
    sourceBytes = Number(res.headers.get("X-LogKit-Source-Bytes")) || 0;
    compressed = res.headers.get("X-LogKit-Compressed") === "1";

    phase = "스트림 수신 중…";
    paintProgress(true);

    let savedDirect = false;
    // 큰 일괄 다운로드는 브라우저 메모리에 통째로 올리지 않고 파일로 흘려 저장한다(HTTPS/localhost Chromium 계열).
    if (window.showSaveFilePicker && res.body) {
      let handle = null;
      try {
        phase = "저장 위치 선택 대기 중…";
        paintProgress(true);
        handle = await window.showSaveFilePicker({ suggestedName: downloadName });
      } catch (pickerErr) {
        if (pickerErr && pickerErr.name === "AbortError") {
          controller.abort();
          const elapsed = fmtElapsed(performance.now() - startedAt);
          setDlBanner("cancel", "취소됨", title, "파일 저장 대화상자에서 취소했습니다 · " + elapsed, 0, false);
          setStatus("추출 취소됨 — " + title);
          pushDlHistory("cancel", "취소", downloadName, "저장 취소 · " + elapsed);
          return;
        }
        handle = null;
      }

      if (handle) {
        writable = await handle.createWritable();
        const reader = res.body.getReader();
        while (true) {
          const { done, value } = await reader.read();
          if (done) break;
          if (value && value.byteLength) {
            await writable.write(value);
            received += value.byteLength;
            paintProgress(false);
          }
        }
        await writable.close();
        writable = null;
        savedDirect = true;
      }
    }

    if (!savedDirect) {
      let blob;
      if (res.body && res.body.getReader) {
        const reader = res.body.getReader();
        const chunks = [];
        while (true) {
          const { done, value } = await reader.read();
          if (done) break;
          if (value && value.byteLength) {
            chunks.push(value);
            received += value.byteLength;
            paintProgress(false);
          }
        }
        phase = "파일 저장 준비 중…";
        paintProgress(true);
        blob = new Blob(chunks, { type: res.headers.get("Content-Type") || "application/octet-stream" });
      } else {
        blob = await res.blob();
        received = blob.size;
      }

      const objectUrl = URL.createObjectURL(blob);
      const a = document.createElement("a");
      a.href = objectUrl;
      a.download = downloadName;
      document.body.appendChild(a);
      a.click();
      a.remove();
      // 대용량 Blob이 브라우저에 완전히 전달되기 전에 해제되지 않도록 지연 정리한다.
      setTimeout(() => URL.revokeObjectURL(objectUrl), 60000);
    }

    const elapsed = fmtElapsed(performance.now() - startedAt);
    const summaryParts = [];
    if (sessionCount > 0) {
      summaryParts.push(num(sessionCount) + "세션" + (fileCount > 0 && fileCount !== sessionCount ? " (" + num(fileCount) + "파일)" : ""));
    }
    if (requestedCount > sessionCount && sessionCount > 0) {
      summaryParts.push("요청 " + num(requestedCount) + "건 중 " + num(requestedCount - sessionCount) + "건 파일 없음");
    }
    summaryParts.push(fmtBytes(received));
    summaryParts.push(elapsed);
    summaryParts.push(savedDirect ? "디스크 저장 완료" : "브라우저 다운로드 전달 완료");
    const doneDetail = summaryParts.join(" · ");
    setDlBanner("ok", "성공", downloadName, doneDetail, 100, false);
    setStatus("추출 성공 — " + downloadName + " (" + fmtBytes(received) + " · " + elapsed + ")", false, true);
    pushDlHistory("ok", "성공", downloadName, doneDetail);
  } catch (err) {
    if (writable) {
      try { await writable.abort(); } catch (_) {}
      writable = null;
    }
    const elapsed = fmtElapsed(performance.now() - startedAt);
    if (err && err.name === "AbortError") {
      const cancelDetail = (received > 0 ? fmtBytes(received) + " 수신 후 취소 · " : "요청 취소 · ") + elapsed;
      setDlBanner("cancel", "취소됨", title, cancelDetail, 0, false);
      setStatus("추출 취소됨 — " + title);
      pushDlHistory("cancel", "취소", downloadName, cancelDetail);
    } else {
      const msg = String((err && err.message) || err || "알 수 없는 오류");
      const failDetail = msg + (received > 0 ? " (" + fmtBytes(received) + " 수신 시점)" : "") + " · " + elapsed;
      setDlBanner("err", "실패", title, failDetail, 100, false);
      setStatus("추출 실패 — " + msg, true);
      pushDlHistory("err", "실패", downloadName, failDetail);
    }
  } finally {
    clearInterval(ticker);
    activeDownload = null;
    setDownloadButtonsBusy(false);
  }
}
// 월 일괄 내려받기는 현재 프로젝트 선택과 에디터 제외 옵션을 넘긴다(프로젝트 열람 키면 서버가 고정한다).
function monthDownloadPath(suffix, format) {
  const p = new URLSearchParams();
  if (state.project) p.set("project", state.project);
  if (format) p.set("format", format);
  if ($("dlexcludeeditor").checked) p.set("excludeEditor", "true");
  const qs = p.toString();
  return "/api/downloads/months/" + encodeURIComponent(state.month) + suffix + (qs ? "?" + qs : "");
}
function selectedDownloadPath(suffix, format) {
  const ids = Array.from(selectedIds);
  const p = new URLSearchParams();
  p.set("ids", ids.join(","));
  if (format) p.set("format", format);
  if (state.month) p.set("month", state.month);
  return "/api/downloads/sessions" + suffix + "?" + p.toString();
}
function startSelectedDownload(suffix, format, kindLabel) {
  const count = selectedIds.size;
  if (count === 0) return;
  if (count > 2000) {
    setDlBanner("err", "실패", kindLabel, "한 번에 최대 2,000세션까지 선택해 내려받을 수 있습니다 (현재 " + num(count) + "세션)", 100, false);
    setStatus("선택 한도 초과 — 최대 2,000세션까지 내려받을 수 있습니다", true);
    return;
  }
  const ext = format ? "." + format + ".zip" : ".csv";
  const prefix = state.month ? "logkit-" + state.month + "-selected-" : "logkit-selected-";
  const fallback = prefix + count + "sessions" + ext;
  downloadFile(selectedDownloadPath(suffix, format), fallback, "선택 " + num(count) + "세션 " + kindLabel);
}
function clearSelection() {
  selectedIds.clear();
  lastCheckedIndex = -1;
  updateSelectionUi();
}
function updateSelectionUi() {
  const count = selectedIds.size;
  let visibleChecked = 0;
  for (const s of visibleSessions) {
    if (selectedIds.has(s.sessionId)) visibleChecked++;
  }
  const allBox = $("sall");
  if (allBox) {
    allBox.disabled = visibleSessions.length === 0;
    allBox.checked = visibleSessions.length > 0 && visibleChecked === visibleSessions.length;
    allBox.indeterminate = visibleChecked > 0 && visibleChecked < visibleSessions.length;
  }
  let totalRows = 0;
  for (const id of selectedIds) {
    const meta = sessionIndex.get(id);
    if (meta) totalRows += Number(meta.total) || 0;
  }
  const bar = $("selbar");
  bar.className = count > 0 ? "row selbar has-sel" : "row selbar";
  if (count === 0) {
    $("selinfo").textContent = "체크박스로 원하는 세션을 선택해 내려받을 수 있습니다 (Shift+클릭 범위 선택)";
  } else {
    const hiddenCount = count - visibleChecked;
    $("selinfo").textContent = "선택 " + num(count) + "세션"
      + (totalRows > 0 ? " (총 " + num(totalRows) + "행)" : "")
      + (hiddenCount > 0 ? " · 현재 필터 밖 " + num(hiddenCount) + "건 포함" : "");
  }
  const disableSel = count === 0 || Boolean(activeDownload);
  $("dlselcsv").disabled = disableSel;
  $("dlselzipcsv").disabled = disableSel;
  $("dlselzipraw").disabled = disableSel;
  $("selclear").disabled = count === 0;
  document.querySelectorAll("#sbody tr").forEach((tr) => {
    const cb = tr.querySelector(".srowchk");
    if (!cb) return;
    const isChecked = selectedIds.has(cb.dataset.id);
    cb.checked = isChecked;
    tr.classList.toggle("checked", isChecked);
  });
}
function num(n) { return Number(n || 0).toLocaleString(); }
function fmtNum(n) {
  return Number(n || 0).toLocaleString(undefined, { maximumFractionDigits: 2 });
}
function rateText(d) {
  return d.value == null ? "–" : esc((d.value * 100).toFixed(1) + (d.unit || "%"));
}

async function loadMonthMetrics() {
  const el = $("monthmetrics");
  if (!state.month) { el.innerHTML = ""; return; }
  const data = await (await api("/api/metrics?" + new URLSearchParams({ month: state.month, project: state.project }))).json();
  let html = "";
  for (const d of data.derived) {
    html += '<span class="chip rate"><b>' + esc(d.name) + "</b> " + rateText(d) + "</span>";
  }
  for (const m of (data.metrics || []).slice(0, 12)) {
    html += '<span class="chip"><b>' + esc(m.key) + "</b> " + num(m.count) + "회"
      + (m.sum ? " · 합계 " + fmtNum(m.sum) : "") + "</span>";
  }
  el.innerHTML = html
    || '<span class="muted">이 달에 집계된 플레이 지표가 없습니다 — 클라이언트에서 GameLogger.Count/Measure를 호출하면 표시됩니다.</span>';
}

// 읽기 전용 키는 파괴적 버튼을 아예 보여 주지 않는다.
function applyPermissions() {
  $("ddel").hidden = !canMutate;
  $("delmonth").hidden = !canMutate;
  $("trashempty").hidden = !canMutate;
}
// 삭제 확인 문구에 쓰는 휴지통 보관 정책 안내
function retentionText() {
  return trashRetentionDays > 0
    ? "휴지통에서 " + trashRetentionDays + "일 안에 복원할 수 있습니다"
    : "휴지통 자동 영구 삭제가 비활성화되어 있습니다";
}

// 프로젝트 목록을 읽어 선택 상자를 채운다. 저장해 둔 프로젝트가 없어졌으면 전체로 돌아간다.
async function loadProjects() {
  const data = await (await api("/api/projects")).json();
  canMutate = data.canMutate !== false;
  trashRetentionDays = Number.isFinite(data.trashRetentionDays) ? data.trashRetentionDays : 7;
  applyPermissions();
  const sel = $("project");
  sel.innerHTML = "";
  // 프로젝트 열람 키는 자기 프로젝트만 볼 수 있으므로 "전체"를 두지 않는다
  if (data.scope) {
    state.project = data.scope;
  } else {
    const all = document.createElement("option");
    all.value = "";
    all.textContent = "전체 프로젝트";
    sel.appendChild(all);
  }
  for (const p of data.projects) {
    const o = document.createElement("option");
    o.value = p.name;
    o.textContent = (p.name || "(이름 없음)") + "  (" + num(p.sessions) + ")";
    sel.appendChild(o);
  }
  if (!data.projects.some((p) => p.name === state.project)) state.project = "";
  sel.value = state.project;
}

async function loadMonths(keep) {
  const seq = ++monthSeq;
  await loadProjects();
  if (seq !== monthSeq) return false;
  const data = await (await api("/api/months?" + new URLSearchParams({ project: state.project }))).json();
  if (seq !== monthSeq) return false;
  const sel = $("month");
  sel.innerHTML = "";
  if (data.months.length === 0) {
    const o = document.createElement("option");
    o.textContent = "데이터 없음";
    o.value = "";
    sel.appendChild(o);
  }
  for (const m of data.months) {
    const o = document.createElement("option");
    o.value = m.month;
    o.textContent = m.month + "  (" + num(m.sessions) + "세션)";
    sel.appendChild(o);
  }
  if (keep && data.months.some((m) => m.month === keep)) sel.value = keep;
  const nextMonth = sel.value || null;
  if (nextMonth !== state.month) {
    selectedIds.clear();
    sessionIndex.clear();
    lastCheckedIndex = -1;
  }
  state.month = nextMonth;
  const cur = data.months.find((m) => m.month === state.month);
  $("monthstats").innerHTML = cur
    ? "세션 <b>" + num(cur.sessions) + "</b> · 로그 <b>" + num(cur.total) + "</b>" +
      ' · 경고 <b class="w">' + num(cur.warnings) + "</b>" +
      ' · 오류 <b class="e">' + num(cur.errors) + "</b>" +
      ' · 예외 <b class="x">' + num(cur.exceptions) + "</b>"
    : "요약 데이터가 없습니다. 클라이언트가 로그를 올리면 여기에 집계됩니다.";
  return true;
}

async function loadSessions() {
  const seq = ++loadSeq;
  if (!state.month) {
    visibleSessions = [];
    $("sbody").innerHTML = "";
    $("scount").textContent = "";
    $("sempty").hidden = false;
    updateSelectionUi();
    return;
  }
  try {
    const p = new URLSearchParams({ month: state.month });
    if (state.project) p.set("project", state.project);
    const ver = state.version;
    if (ver) p.set("version", ver);
    if ($("sq").value.trim()) p.set("q", $("sq").value.trim());
    if ($("sonly").checked) p.set("onlyIssues", "true");
    p.set("sort", $("ssort").value);
    let data = await (await api("/api/sessions?" + p)).json();
    if (seq !== loadSeq) return;
    if (ver && !data.versions.includes(ver)) {
      // 저장해 둔 버전이 이 달에 없으면 모든 버전으로 다시 조회
      p.delete("version");
      data = await (await api("/api/sessions?" + p)).json();
      if (seq !== loadSeq) return;
    }
    renderVersions(data.versions, data.versions.includes(ver) ? ver : "");
    state.session = null;
    $("detail").hidden = true;
    $("dmetrics").innerHTML = "";
    const body = $("sbody");
    body.innerHTML = "";
    visibleSessions = data.sessions || [];
    lastCheckedIndex = -1;
    $("sempty").hidden = visibleSessions.length > 0;
    $("scount").textContent = num(data.count) + "세션";
    visibleSessions.forEach((s, idx) => {
      sessionIndex.set(s.sessionId, s);
      const tr = document.createElement("tr");
      const checked = selectedIds.has(s.sessionId);
      tr.className = checked ? "click checked" : "click";
      tr.innerHTML =
        '<td class="selcol"><input type="checkbox" class="srowchk" data-id="' + esc(s.sessionId) + '"' + (checked ? " checked" : "") + "></td>" +
        "<td>" + esc(toLocal(s.dateUtc)) + "</td>" +
        "<td>" + esc(endLocal(s.dateUtc, s.durationSec, true)) + "</td>" +
        "<td>" + esc(s.platform) + (s.isEditor ? ' <span class="badge ed">에디터</span>' : "") + "</td>" +
        "<td>" + esc(s.appVersion) + "</td>" +
        "<td>" + esc(fmtDuration(s.durationSec)) + "</td>" +
        "<td>" + num(s.total) + "</td>" +
        '<td class="w">' + (s.warnings ? num(s.warnings) : "") + "</td>" +
        '<td class="e">' + (s.errors ? num(s.errors) : "") + "</td>" +
        '<td class="x">' + (s.exceptions ? num(s.exceptions) : "") + "</td>" +
        "<td>" + (s.endedCleanly ? '<span class="badge ok">정상</span>' : '<span class="badge crash">비정상</span>') + "</td>" +
        '<td class="id">' + esc(s.sessionId) + "</td>";
      const cb = tr.querySelector(".srowchk");
      const selCell = tr.querySelector(".selcol");
      const applyCheck = (targetChecked, shift) => {
        if (shift && lastCheckedIndex >= 0 && lastCheckedIndex < visibleSessions.length) {
          const from = Math.min(lastCheckedIndex, idx);
          const to = Math.max(lastCheckedIndex, idx);
          for (let i = from; i <= to; i++) {
            if (targetChecked) selectedIds.add(visibleSessions[i].sessionId);
            else selectedIds.delete(visibleSessions[i].sessionId);
          }
        } else {
          if (targetChecked) selectedIds.add(s.sessionId);
          else selectedIds.delete(s.sessionId);
        }
        lastCheckedIndex = idx;
        updateSelectionUi();
      };
      cb.onclick = (ev) => {
        ev.stopPropagation();
        applyCheck(cb.checked, ev.shiftKey);
      };
      selCell.onclick = (ev) => {
        ev.stopPropagation();
        if (ev.target === cb) return;
        cb.checked = !cb.checked;
        applyCheck(cb.checked, ev.shiftKey);
      };
      tr.onclick = () => {
        document.querySelectorAll("#sbody tr").forEach((r) => r.classList.remove("sel"));
        tr.classList.add("sel");
        openSession(s.sessionId).catch(showError);
      };
      body.appendChild(tr);
    });
    updateSelectionUi();
    await loadMonthMetrics();
  } catch (err) {
    if (seq === loadSeq) showError(err);
  }
}

function renderVersions(versions, current) {
  const sel = $("sver");
  sel.innerHTML = '<option value="">모든 버전</option>' + versions.map((v) =>
    '<option value="' + esc(v) + '">' + esc(v || "(버전 없음)") + "</option>").join("");
  sel.value = current;
}

async function openSession(id) {
  state.session = id;
  state.offset = 0;
  $("detail").hidden = false;
  $("dsid").textContent = id;
  await loadDetail();
}

function selectedLevels() {
  return ["Info", "Warning", "Error", "Assert", "Exception"].filter((l) => $("lv-" + l).checked);
}

function detailQuery(offset) {
  const p = new URLSearchParams();
  const levels = selectedLevels();
  if (levels.length > 0 && levels.length < 5) p.set("levels", levels.join(","));
  if ($("dcat").value.trim()) p.set("category", $("dcat").value.trim());
  if ($("dscene").value.trim()) p.set("scene", $("dscene").value.trim());
  if ($("dq").value.trim()) p.set("q", $("dq").value.trim());
  p.set("offset", String(offset));
  p.set("limit", String(LIMIT));
  return p;
}

// 레벨을 모두 해제하면 서버에 묻지 않고 0건으로 보여 준다(서버 기본값은 전체 레벨).
function renderDetailEmpty(id) {
  $("dsid").textContent = id;
  $("dmeta").innerHTML = "";
  $("dmetrics").innerHTML = "";
  $("dpos").textContent = "0 / 0";
  $("dprev").disabled = true;
  $("dnext").disabled = true;
  $("ebody").innerHTML = "";
  $("eempty").textContent = "레벨을 하나 이상 선택하세요.";
  $("eempty").hidden = false;
}

async function loadDetail() {
  const id = state.session;
  if (!id) return;
  const seq = ++detailSeq;
  if (selectedLevels().length === 0) {
    state.matched = 0;
    renderDetailEmpty(id);
    return;
  }
  try {
    const data = await (await api("/api/sessions/" + encodeURIComponent(id) + "?" + detailQuery(state.offset))).json();
    if (seq !== detailSeq || state.session !== id) return;
    state.matched = data.matched;
    $("dmeta").innerHTML =
      "시작 <b>" + esc(toLocal(data.dateUtc)) + "</b> · 종료 <b>" + esc(endLocal(data.dateUtc, data.durationSec, false)) + "</b> · 지속 <b>" + esc(fmtDuration(data.durationSec)) + "</b> · " +
      (data.endedCleanly ? '<span class="badge ok">정상 종료</span>' : '<span class="badge crash">비정상 종료</span>') +
      (data.isEditor ? ' <span class="badge ed">에디터</span>' : "") +
      " · 플랫폼 <b>" + esc(data.platform) + "</b> · 버전 <b>" + esc(data.appVersion) + "</b>" +
      " · 로그 <b>" + num(data.total) + "</b>" +
      ' · 경고 <b class="w">' + num(data.warnings) + "</b>" +
      ' · 오류 <b class="e">' + num(data.errors) + "</b>" +
      ' · 예외 <b class="x">' + num(data.exceptions) + "</b>" +
      (data.hasCsv ? "" : ' · <span class="e">세션 파일 없음(요약만 존재)</span>');
    $("dpos").textContent = data.matched === 0
      ? "0 / 0"
      : (state.offset + 1) + "–" + (state.offset + data.returned) + " / " + num(data.matched);
    $("dprev").disabled = state.offset <= 0;
    $("dnext").disabled = state.offset + data.returned >= data.matched;

    let metricsHtml = "";
    if (data.derived && data.derived.length) {
      metricsHtml += '<div class="row">' + data.derived.map((d) =>
        '<span class="chip rate"><b>' + esc(d.name) + "</b> " + rateText(d) + '</span>').join("") + "</div>";
    }
    const metrics = data.metrics || [];
    if (metrics.length) {
      let rows = "";
      for (const m of metrics) {
        rows += "<tr><td>" + esc(m.key) + "</td><td>" + num(m.count) + "</td><td>"
          + (m.count ? fmtNum(m.avg) : "–") + "</td><td>" + fmtNum(m.sum) + "</td></tr>";
      }
      metricsHtml += '<div class="tablewrap" style="max-height:200px"><table>'
        + '<thead><tr><th>지표</th><th>횟수</th><th>평균</th><th>합계</th></tr></thead><tbody>' + rows + "</tbody></table></div>";
    }
    $("dmetrics").innerHTML = metricsHtml;

    const body = $("ebody");
    body.innerHTML = "";
    $("eempty").textContent = "조건에 맞는 항목이 없습니다.";
    $("eempty").hidden = data.entries.length > 0;
    for (const e of data.entries) {
      const tr = document.createElement("tr");
      tr.className = "click";
      const lv = (e.level || "info").toLowerCase();
      tr.innerHTML =
        "<td>" + esc(toLocal(e.timestampUtc)) + "</td>" +
        '<td><span class="lv ' + esc(lv) + '">' + esc(e.level) + "</span></td>" +
        "<td>" + esc(e.category) + "</td>" +
        "<td>" + esc(e.scene) + "</td>" +
        '<td class="msg">' + esc(e.message.split("\n")[0]) + "</td>";
      tr.onclick = () => toggleRow(tr, e);
      body.appendChild(tr);
    }
  } catch (err) {
    if (seq === detailSeq) showError(err);
  }
}

function toggleRow(tr, e) {
  const next = tr.nextElementSibling;
  if (next && next.className === "xrow") { next.remove(); return; }
  document.querySelectorAll("#ebody tr.xrow").forEach((r) => r.remove());
  const x = document.createElement("tr");
  x.className = "xrow";
  let html = '<td colspan="5"><span class="xlabel">메시지 전문</span><pre>' + esc(e.message) + "</pre>";
  if (e.dataJson) {
    let pretty = e.dataJson;
    try { pretty = JSON.stringify(JSON.parse(e.dataJson), null, 2); } catch (_) {}
    html += '<span class="xlabel">데이터 (dataJson)</span><pre>' + esc(pretty) + "</pre>";
  }
  if (e.stackTrace) html += '<span class="xlabel">스택트레이스</span><pre>' + esc(e.stackTrace) + "</pre>";
  x.innerHTML = html + "</td>";
  tr.after(x);
}

async function refreshAll() {
  try {
    if (!(await loadMonths(state.month))) return;
    await loadSessions();
    await loadTrash();
  } catch (err) { showError(err); }
}

// ─── 휴지통 ───
async function loadTrash() {
  const data = await (await api("/api/trash")).json();
  $("trashcount").textContent = data.items.length ? "(" + num(data.items.length) + ")" : "";
  $("trashinfo").textContent = (data.retentionDays > 0
    ? "삭제한 세션은 " + data.retentionDays + "일 동안 보관한 뒤 자동으로 영구 삭제됩니다"
    : "휴지통 자동 영구 삭제가 비활성화되어 있습니다") + " · " + num(data.items.length) + "건";
  $("trashnone").hidden = data.items.length > 0;
  $("trashempty").disabled = data.items.length === 0 || !canMutate;
  const body = $("trashbody");
  body.innerHTML = "";
  for (const item of data.items) {
    const r = item.row || {};
    const tr = document.createElement("tr");
    // 읽기 전용 키에는 복원/영구 삭제 버튼을 만들지 않는다
    const acts = canMutate
      ? '<td style="white-space:nowrap"><button data-act="restore">복원</button> <button data-act="purge" class="danger">영구 삭제</button></td>'
      : "<td></td>";
    tr.innerHTML =
      "<td>" + esc(toLocal(item.deletedUtc)) + "</td>" +
      "<td>" + esc(toLocal(item.purgeAtUtc)) + "</td>" +
      "<td>" + esc(r.dateUtc ? toLocal(r.dateUtc) : "–") + "</td>" +
      "<td>" + esc(r.platform || "–") + "</td>" +
      "<td>" + esc(r.appVersion || "–") + "</td>" +
      "<td>" + (r.total != null ? num(r.total) : "–") + "</td>" +
      '<td class="id">' + esc(item.sessionId) + "</td>" +
      acts;
    if (canMutate) {
      tr.querySelector('[data-act="restore"]').onclick = () => trashAction(item.sessionId, "restore");
      tr.querySelector('[data-act="purge"]').onclick = () => trashAction(item.sessionId, "purge");
    }
    body.appendChild(tr);
  }
}

async function trashAction(id, act) {
  try {
    if (act === "restore") {
      await api("/api/trash/" + encodeURIComponent(id) + "/restore", { method: "POST" });
      setStatus("세션 복원 완료 — " + id);
    } else {
      if (!confirm("세션 " + id + " 을 영구 삭제합니다. 되돌릴 수 없습니다. 계속할까요?")) return;
      await api("/api/trash/" + encodeURIComponent(id), { method: "DELETE" });
      setStatus("영구 삭제 완료 — " + id);
    }
    await refreshAll();
  } catch (err) { setStatus(String(err.message || err), true); }
}

async function connect() {
  localStorage.setItem(KEY_STORE, $("key").value.trim());
  try {
    await fetch("/health").then((r) => r.text());
    await refreshAll();
    setStatus("연결됨 — " + (state.month || "데이터 없음"));
  } catch (err) {
    setStatus(String(err.message || err), true);
  }
}

$("connect").onclick = connect;
$("key").addEventListener("keydown", (ev) => { if (ev.key === "Enter") connect(); });
$("refresh").onclick = () => connect();
$("month").onchange = async () => { state.month = $("month").value || null; clearSelection(); sessionIndex.clear(); await loadSessions(); setStatus("연결됨 — " + (state.month || "데이터 없음")); };
$("project").onchange = async () => {
  state.project = $("project").value;
  try { localStorage.setItem(PROJECT_STORE, state.project); } catch (_) {}
  clearSelection();
  sessionIndex.clear();
  await loadMonths(state.month);
  await loadSessions();
  setStatus("연결됨 — " + (state.project || "전체 프로젝트") + " / " + (state.month || "데이터 없음"));
};
$("sq").addEventListener("keydown", (ev) => { if (ev.key === "Enter") loadSessions(); });
$("ssort").onchange = loadSessions;
$("sonly").onchange = loadSessions;
$("sver").onchange = () => {
  state.version = $("sver").value;
  try { localStorage.setItem(VER_STORE, state.version); } catch (_) {}
  loadSessions();
};

$("dapply").onclick = () => { state.offset = 0; loadDetail(); };
$("dq").addEventListener("keydown", (ev) => { if (ev.key === "Enter") { state.offset = 0; loadDetail(); } });
for (const l of ["Info", "Warning", "Error", "Assert", "Exception"]) $("lv-" + l).onchange = () => { state.offset = 0; loadDetail(); };
$("dprev").onclick = () => { state.offset = Math.max(0, state.offset - LIMIT); loadDetail(); };
$("dnext").onclick = () => { state.offset = state.offset + LIMIT; loadDetail(); };
$("dclose").onclick = () => { $("detail").hidden = true; state.session = null; };
$("dcsv").onclick = () => state.session && downloadFile("/api/sessions/" + encodeURIComponent(state.session) + "/csv", state.session + ".csv", "세션 CSV (" + state.session + ")");
$("draw").onclick = () => state.session && downloadFile("/api/sessions/" + encodeURIComponent(state.session) + "/raw", state.session + ".jsonl.gz", "세션 RAW (" + state.session + ")");
$("dlexcludeeditor").onchange = () => {
  try { localStorage.setItem(DL_EXCLUDE_EDITOR_STORE, $("dlexcludeeditor").checked ? "1" : "0"); } catch (_) {}
};
$("dlmonthcsv").onclick = () => state.month && downloadFile(monthDownloadPath(".csv"), "logkit-" + state.month + ".csv", "이 달 통합 CSV (" + state.month + ")");
$("dlmonthzipcsv").onclick = () => state.month && downloadFile(monthDownloadPath(".zip", "csv"), "logkit-" + state.month + "-csv.zip", "이 달 전체 CSV ZIP (" + state.month + ")");
$("dlmonthzipraw").onclick = () => state.month && downloadFile(monthDownloadPath(".zip", "raw"), "logkit-" + state.month + "-raw.zip", "이 달 전체 RAW ZIP (" + state.month + ")");
$("dlcancel").onclick = () => { if (activeDownload) activeDownload.controller.abort(); };
$("dlhide").onclick = () => { $("dlbox").hidden = true; };
$("dlhistbtn").onclick = () => { $("dlhist").hidden = !$("dlhist").hidden; };
$("sall").onchange = () => {
  const checked = $("sall").checked;
  for (const s of visibleSessions) {
    if (checked) selectedIds.add(s.sessionId);
    else selectedIds.delete(s.sessionId);
  }
  lastCheckedIndex = -1;
  updateSelectionUi();
};
$("selnoeditor").onclick = () => {
  selectedIds.clear();
  for (const s of visibleSessions) {
    if (!s.isEditor) selectedIds.add(s.sessionId);
  }
  lastCheckedIndex = -1;
  updateSelectionUi();
};
$("selclear").onclick = clearSelection;
$("dlselcsv").onclick = () => startSelectedDownload(".csv", null, "통합 CSV");
$("dlselzipcsv").onclick = () => startSelectedDownload(".zip", "csv", "CSV ZIP");
$("dlselzipraw").onclick = () => startSelectedDownload(".zip", "raw", "RAW ZIP");
$("ddel").onclick = async () => {
  const id = state.session;
  if (!id || !confirm("세션 " + id + " 을 휴지통으로 옮깁니다. 휴지통에서 7일 안에 복원할 수 있습니다. 계속할까요?")) return;
  try {
    await api("/api/sessions/" + encodeURIComponent(id), { method: "DELETE" });
    selectedIds.delete(id);
    setStatus("휴지통으로 이동 — " + id);
    await refreshAll();
  } catch (err) { setStatus(String(err.message || err), true); }
};
$("delmonth").onclick = async () => {
  const month = state.month;
  if (!month) return;
  if (!confirm(month + " 의 모든 프로젝트 세션을 휴지통으로 옮기고 월 요약을 지웁니다. 휴지통에서 세션별로 복원할 수 있습니다. 계속할까요?")) return;
  if (prompt("확인하려면 월 키를 입력하세요: " + month) !== month) { setStatus("삭제 취소"); return; }
  try {
    const res = await api("/api/months/" + month, { method: "DELETE" });
    const data = await res.json();
    clearSelection();
    sessionIndex.clear();
    setStatus("휴지통으로 이동 — " + data.month + " (세션 " + data.deletedSessions + "건)");
    await refreshAll();
  } catch (err) { setStatus(String(err.message || err), true); }
};

$("trashtoggle").onclick = async () => {
  const box = $("trash");
  box.hidden = !box.hidden;
  if (!box.hidden) {
    try { await loadTrash(); box.scrollIntoView({ behavior: "smooth", block: "start" }); }
    catch (err) { setStatus(String(err.message || err), true); }
  }
};
$("trashclose").onclick = () => { $("trash").hidden = true; };
$("trashempty").onclick = async () => {
  if (!confirm("휴지통의 모든 세션을 영구 삭제합니다. 되돌릴 수 없습니다. 계속할까요?")) return;
  try {
    const data = await (await api("/api/trash", { method: "DELETE" })).json();
    setStatus("휴지통 비움 — " + data.purged + "건");
    await loadTrash();
  } catch (err) { setStatus(String(err.message || err), true); }
};

$("key").value = getKey();
if (getKey()) connect();
</script>
</body>
</html>
""";
}
