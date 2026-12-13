import assert from "node:assert/strict";
import { JSDOM } from "jsdom";

const css = `
*{box-sizing:border-box}
:root{color-scheme:light;--ink:#142f36;--muted:#516975;--green:#066451;--line:#d4e1e1;--light:#edf7f2}
body{margin:0;background:#f2f5f5;color:var(--ink);font:16px/1.55 -apple-system,BlinkMacSystemFont,"Segoe UI",sans-serif}
main{width:min(100% - 36px,980px);margin:36px auto 42px}
header,footer,.brand,.stamp,summary,.status{display:flex;align-items:center;gap:12px}
header,footer,summary{justify-content:space-between;flex-wrap:wrap}
header{margin-bottom:20px}
.brand{font-size:21px;font-weight:750;letter-spacing:-.03em}
.brand svg{width:38px;height:38px;display:block}
.stamp,footer,.muted{font-size:14px;color:var(--muted)}
.stamp{flex-wrap:wrap;gap:4px 14px}
section,details{background:white;border:1px solid var(--line);border-radius:17px;margin:16px 0;overflow:hidden}
.overview{padding:32px;background:#0e4043;color:white;border:0}
h1,h2,h3,p{margin:0}
h1,h2{line-height:1.17;letter-spacing:-.035em}
h1{font-size:clamp(26px,4vw,39px);margin:10px 0}
h2,summary{font-size:21px;font-weight:680}
h3{font-size:16px}
.status{color:#98edc9;font-size:14px;font-weight:650;gap:8px}
.status:before{content:"";width:9px;height:9px;border-radius:50%;background:currentColor}
.overview p{color:#dcf0ee;max-width:69ch}
.metrics{display:grid;grid-template-columns:repeat(3,minmax(0,1fr));margin-top:28px;gap:20px}
.metric{display:flex;flex-direction:column;gap:2px;border-top:1px solid #538282;padding-top:15px;color:#c4dfdf;font-size:14px}
.metric strong{font-size:32px;line-height:1.15;color:white;font-variant-numeric:tabular-nums}
.checks{padding:26px 30px 10px}
ul{list-style:none;padding:0;margin:10px 0 0}
li{display:grid;grid-template-columns:24px 1fr;gap:13px;padding:15px 0}
li+li{border-top:1px solid var(--line)}
li:before{content:"✓";background:#dff4ea;color:var(--green);font-weight:750;text-align:center;line-height:24px;height:24px;border-radius:50%}
li p{font-size:15px;color:var(--muted);margin-top:3px}
summary{cursor:pointer;padding:21px 30px;list-style:none;letter-spacing:-.02em}
summary::-webkit-details-marker{display:none}
summary:after{content:"+";font-size:22px;color:var(--green)}
details[open] summary:after{content:"−"}
table{width:100%;border-collapse:collapse;font-size:14px;font-variant-numeric:tabular-nums}
th,td{padding:10px 14px;text-align:left;border-bottom:1px solid var(--line)}
th{font-weight:600;background:#f3f7f6}
th:first-child,td:first-child{padding-left:30px}
td:first-child{font-weight:650}
td:last-child{color:var(--green);font-weight:550}
td:nth-child(3),td:nth-child(4),th:nth-child(3),th:nth-child(4){text-align:right}
tr.recovered{background:var(--light)}
details p{padding:16px 30px 20px}
aside{padding:18px 24px;border-left:4px solid #bea14f;background:#fcf8e9;border-radius:3px 12px 12px 3px;font-size:15px}
footer{margin-top:20px}
@media(max-width:660px){
  main{width:calc(100% - 24px);margin:18px auto}
  .overview,.checks,summary{padding:20px}
  .metrics{gap:10px;margin-top:18px}
  .metric{font-size:12px;overflow-wrap:anywhere}
  .metric strong{font-size:24px}
  table,tbody,td{display:block}
  thead{display:none}
  tr{display:grid;grid-template-columns:1fr 1fr;gap:4px;padding:14px 20px;border-top:1px solid var(--line)}
  td,td:first-child{padding:0;border:0;font-size:13px}
  td:nth-child(2),td:last-child{grid-column:1/-1}
  td:nth-child(3){text-align:left}
  details p{padding:16px 20px;border-top:1px solid var(--line)}
}
@media print{
  @page{margin:12mm}
  body{background:white;font-size:13px}
  main{width:100%;margin:0}
  .overview{background:white;border:1px solid var(--line);padding:18px}
  .overview,.overview p,.metric,.metric strong,.status{color:var(--ink)}
  li,aside,details,tr{break-inside:avoid}
  li{padding:10px 0}summary:after{display:none}
}`;

const esc = value => String(value).replaceAll("&","&amp;").replaceAll("<","&lt;").replaceAll(">","&gt;");

export function renderReport(r) {
  assert.ok(r.passed && r.scope === "synthetic_loopback" && r.matrixUnchanged);
  assert.equal(r.cases.length, 12);
  assert.equal(r.recoveredReceipts, r.uploaded + r.duplicates);
  const when = new Date(r.checkedUtc).toLocaleString("ru-RU", {
    timeZone:"Europe/Oslo", day:"numeric", month:"long", year:"numeric", hour:"2-digit", minute:"2-digit"
  });
  const system = ({darwin:"macOS", win32:"Windows", linux:"Linux"})[r.platform] ?? r.platform;
  const lost = r.cases.find(c => c.recoveredAfterLostResponse);
  const reopened = r.cases.find(c => c.afterReopen);
  const checks = [
    ["Выбор письма и фазы", "Панель распознала номер проекта во всех 12 темах. Экспорт начинался по нажатию. Для сотрудника отдела продаж была видна только его фаза."],
    ["Потеря ответа на " + lost.id, "После записи сервером панель потеряла ответ. Проверка статуса по сохранённому ID вернула квитанцию без второй отправки."],
    ["Закрытие панели после отправки " + reopened.id, "При смене учётной записи ID оставался скрытым. Когда владелец открыл панель с другим письмом, она автоматически проверила предыдущую запись."],
    ["Дубль и исправление фазы", "Повтор T01 с выбором другой фазы вернул исходную папку без загрузки EML. Оператор перенёс письмо и вернул его через историю. Остался один файл."],
    ["Восстановление архива", "В отдельной копии совпали хеш базы и SHA-256 всех писем. После запуска второй тестовой службы открылись все квитанции, включая дубль."],
    ["Обнаружение повреждения", "В отдельной копии к файлу T01 добавлен один байт. Проверка выявила расхождение по ID и вернула код 2. Остальные " + r.damagedCopy.verified + " писем прошли проверку."]
  ];
  const rows = r.cases.map(c => `<tr${c.recoveredAfterLostResponse ? ' class="recovered"' : ""}>
    <td>${esc(c.id)}</td><td>${esc(c.phase)}</td><td>${c.size.toLocaleString("ru-RU")} Б</td>
    <td>${esc(c.elapsedMs)} мс</td><td>${c.afterReopen ? "При открытии панели" : c.recoveredAfterLostResponse ? "По запросу статуса" : "Сразу"}</td></tr>`).join("");
  const document = `<!DOCTYPE html>
<html lang="ru"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'; base-uri 'none'">
<title>Arkiver · Локальная проверка ${esc(r.series)}</title><style>${css}</style></head>
<body><main>
<header><div class="brand"><svg aria-hidden="true" viewBox="0 0 40 40" fill="none">
<rect width="40" height="40" rx="11" fill="#066451"/><path d="M10 17h20v13H10zM8 11h24v6H8z" stroke="white" stroke-width="2" stroke-linejoin="round"/><path d="M17 22h6" stroke="white" stroke-width="2.5" stroke-linecap="round"/></svg>
Arkiver</div><div class="stamp"><span>Версия ${esc(r.version)}</span><span>${esc(when)} · Осло</span></div></header>
<section class="overview"><div class="status">Локальная проверка пройдена</div>
<h1>Архив восстановлен</h1>
<p>Все письма совпали с тестовыми оригиналами. Проверка отдельной повреждённой копии точно указала на изменённое письмо.</p>
<div class="metrics">
<div class="metric"><strong>${r.filesVerified} / 12</strong>Писем проверено</div>
<div class="metric"><strong>${r.recoveredReceipts} / 13</strong>Квитанций открыто</div>
<div class="metric"><strong>0</strong>Повторных загрузок</div></div></section>
<section class="checks"><h2>Что проверили</h2><ul>${checks.map(([title,body]) =>
  `<li><div><h3>${esc(title)}</h3><p>${esc(body)}</p></div></li>`).join("")}</ul></section>
<details open><summary>Серия ${esc(r.series)}</summary>
<table aria-label="Проверка синтетических писем"><thead><tr><th>Тест</th><th>Фаза</th><th>EML</th><th>Время</th><th>Квитанция</th></tr></thead><tbody>${rows}</tbody></table>
<p class="muted">Время от нажатия в тестовой панели до квитанции включает локальный обмен по HTTP. Для ${esc(lost.id)} учтён запрос статуса, для ${esc(reopened.id)} также смена учётной записи и перезапуск панели. Эти значения не прогнозируют скорость работы через VPN.</p></details>
<aside><strong>Границы проверки.</strong> Использованы синтетические письма, имитация Outlook и входа в Microsoft 365. Работа на Windows под учётной записью службы, права NTFS и сеть ARE остаются непроверенными. Матрица приёмки не заполнена.</aside>
<footer><span>Arkiver · ${esc(system)} ${esc(r.arch)} · 127.0.0.1</span><span>Автономный отчёт</span></footer>
</main></body></html>`;
  const dom = new JSDOM(document);
  try {
    const page = dom.window.document;
    assert.equal(page.querySelectorAll("tbody tr").length, 12);
    assert.deepEqual([...page.querySelectorAll("tr.recovered td:first-child")].map(td => td.textContent), [lost.id, reopened.id]);
    assert.equal(page.querySelectorAll("script, [src], [href], form").length, 0);
  } finally { dom.window.close(); }
  return document;
}
