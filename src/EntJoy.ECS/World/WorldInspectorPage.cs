using System.Text;

namespace EntJoy.ECS
{
    internal static class WorldInspectorPage
    {
        // 静态只读页面：数据只从同源 GET /world 获取，不向 World 发写请求。
        internal static readonly byte[] Html = Encoding.UTF8.GetBytes("""
<!doctype html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<title>EntJoy Inspector · 只读</title>
<style>
:root{font-family:ui-monospace,SFMono-Regular,Consolas,monospace;color-scheme:dark;background:#11151c;color:#d8dee9}
*{box-sizing:border-box}body{margin:0}header{display:flex;align-items:baseline;gap:16px;padding:16px 22px;border-bottom:1px solid #2b3440;background:#161b24}
h1{margin:0;font-size:19px;color:#f0f4f8}header span{color:#7f8da3;font-size:12px}
main{padding:18px 22px}.bar{display:flex;flex-wrap:wrap;align-items:center;gap:10px;margin-bottom:14px}
button{border:1px solid #3b4758;border-radius:6px;background:#202938;color:#d8dee9;padding:7px 12px;font:inherit;cursor:pointer}
button:hover{border-color:#6ea8fe;color:#fff}button:disabled{opacity:.45;cursor:default}
#status{color:#8fa0b8;font-size:13px;margin-left:auto}.error{color:#ff9b9b!important}
.layout{display:grid;grid-template-columns:minmax(260px,360px) 1fr;gap:18px;align-items:start}
aside,section.panel{background:#161b24;border:1px solid #2b3440;border-radius:9px}
aside{padding:12px;position:sticky;top:12px}input[type=search]{width:100%;padding:9px 10px;border-radius:6px;border:1px solid #3b4758;background:#0f131a;color:#e5edf7;font:inherit;outline:none}
input[type=search]:focus{border-color:#6ea8fe}#list{margin-top:10px;max-height:70vh;overflow:auto}
.entity{display:block;width:100%;text-align:left;margin:0 0 5px;background:#19212d;border-color:transparent;font-size:13px}
.entity.selected{border-color:#6ea8fe;background:#1d2c40}.entity small{display:block;color:#8294ae;margin-top:4px;word-break:break-word}
section.panel{padding:16px;min-height:180px;margin-bottom:16px}.muted{color:#8494aa;font-size:13px}
h2{font-size:15px;margin:0 0 10px;color:#edf2f8}h3{font-size:13px;margin:16px 0 6px;color:#9fc5ff}
table{border-collapse:collapse;width:100%;font-size:13px}th,td{text-align:left;padding:5px 8px;border-bottom:1px solid #252e3b;vertical-align:top;word-break:break-word}
th{color:#8fa0b8;font-weight:500;width:36%}.badge{display:inline-block;margin:2px 4px 2px 0;padding:1px 6px;border-radius:4px;background:#243247;color:#a9caff;font-size:12px}
#diff ul{margin:8px 0 0;padding-left:20px;font-size:13px;line-height:1.65}code{color:#b5d4ff}.empty{padding:30px 10px;text-align:center;color:#77879e}
.layers{display:flex;gap:12px;overflow:auto;padding:4px 2px 12px}.layer{min-width:190px;flex:1;border:1px solid #2a3544;border-radius:8px;padding:10px;background:#121822}
.layer-title{font-size:12px;color:#8fa0b8;margin-bottom:8px}.node{border:1px solid #35465b;border-left:3px solid #6ea8fe;border-radius:6px;padding:8px;margin-bottom:8px;background:#1a2432}
.node strong{display:block;color:#e7effb;font-size:13px;margin-bottom:5px}.node small{display:block;color:#92a4bb;font-size:11px;line-height:1.6;word-break:break-word}
.jobs{display:grid;gap:7px}.job-row{display:grid;grid-template-columns:minmax(170px,1.3fr) minmax(120px,.8fr) 78px minmax(180px,2fr);gap:8px;align-items:center;font-size:12px}
.job-name{color:#d5e3f5;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}.job-meta{color:#8fa0b8}.job-track{height:14px;background:#10161f;border:1px solid #273243;border-radius:4px;position:relative;overflow:hidden}
.job-bar{position:absolute;top:2px;bottom:2px;min-width:2px;border-radius:3px;background:#6ea8fe}.job-bar[data-kind="IJobParallelFor"]{background:#e2b86b}.job-bar[data-kind="IJobFor"]{background:#9ad4a4}
.query-summary{font-size:13px;line-height:1.8}.query-summary code{background:#1d2938;padding:1px 5px;border-radius:4px}
@media(max-width:760px){.layout{grid-template-columns:1fr}aside{position:static}#status{margin-left:0;width:100%}}
</style>
</head>
<body>
<header><h1>EntJoy Inspector</h1><span>只读调试面 · GET /world · GET /schedule · GET /jobs</span></header>
<main>
<div class="bar">
<button id="refresh" type="button">刷新</button>
<button id="baseline" type="button" disabled>设为基线</button>
<button id="clearBaseline" type="button" disabled>清除基线</button>
<label class="muted"><input id="auto" type="checkbox"> 每 2 秒刷新</label>
<span id="status">等待数据…</span>
</div>
<div class="layout">
<aside><input id="search" type="search" placeholder="筛选实体、组件或字段值" autocomplete="off" spellcheck="false"><div id="list"></div></aside>
<div><section class="panel" id="query"></section><section class="panel" id="graph"></section><section class="panel" id="timeline"></section><section class="panel" id="diff"></section><section class="panel" id="detail"></section></div>
</div>
</main>
<script>
const $ = id => document.getElementById(id);
let current = null, baseline = null, selected = null, loading = false, timer = null, schedule = null, jobs = null;
const key = e => e.id + ':' + e.version;
const text = v => typeof v === 'string' ? v : JSON.stringify(v);
const componentFields = c => c.fieldsAvailable && c.fields ? Object.entries(c.fields).map(([k, v]) => k + '=' + text(v)).join(' ') : '';
function setStatus(message, error) { $('status').textContent = message; $('status').classList.toggle('error', !!error); }
function refreshButtons() { $('baseline').disabled = !current; $('clearBaseline').disabled = !baseline; }
function renderQuery(entities, query) {
  const panel = $('query'); panel.replaceChildren(); const title = document.createElement('h2'); title.textContent = '只读查询台'; panel.append(title);
  const summary = document.createElement('div'); summary.className = 'query-summary';
  if (!current) { summary.className = 'muted'; summary.textContent = '等待已发布快照'; panel.append(summary); return; }
  const groups = new Map();
  for (const e of entities) { const signature = e.components.map(c => c.type.split('.').pop()).sort().join(' + ') || '无组件'; groups.set(signature, (groups.get(signature) || 0) + 1); }
  summary.append(document.createTextNode(query ? '当前筛选 ' : '全体实体'), document.createTextNode('：'));
  if (query) { const code = document.createElement('code'); code.textContent = query; summary.append(code, document.createTextNode(' · ')); }
  summary.append(document.createTextNode(`命中 ${entities.length} / ${current.entityCount} 个实体 · ${groups.size} 种组件组合`));
  panel.append(summary);
  for (const [signature, count] of groups) { const line = document.createElement('div'); line.className = 'muted'; line.textContent = `${signature} × ${count}`; panel.append(line); }
}
function renderList() {
  const list = $('list'); list.replaceChildren();
  if (!current) return;
  const query = $('search').value.trim().toLowerCase();
  const entities = current.entities.filter(e => !query || (`${key(e)} ${e.components.map(c => c.type + ' ' + componentFields(c)).join(' ')}`).toLowerCase().includes(query));
  renderQuery(entities, query);
  const note = document.createElement('div'); note.className = 'muted'; note.textContent = `${entities.length} / ${current.entities.length} 个实体`; list.append(note);
  if (!entities.length) { const empty = document.createElement('div'); empty.className = 'empty'; empty.textContent = '没有匹配实体'; list.append(empty); return; }
  for (const e of entities) {
    const button = document.createElement('button'); button.type = 'button'; button.className = 'entity' + (key(e) === selected ? ' selected' : '');
    button.textContent = `Entity ${e.id} · v${e.version}`;
    const small = document.createElement('small'); small.textContent = e.components.map(c => c.type.split('.').pop()).join(' · ') || '无组件'; button.append(small);
    button.addEventListener('click', () => { selected = key(e); renderList(); renderDetail(); });
    list.append(button);
  }
}
function renderGraph() {
  const panel = $('graph'); panel.replaceChildren(); const title = document.createElement('h2'); title.textContent = '系统依赖图（调度分层）'; panel.append(title);
  if (!schedule || !Array.isArray(schedule.layers) || schedule.layers.length === 0) { const note = document.createElement('div'); note.className = 'muted'; note.textContent = '当前发布未包含已注册系统。调用 Publish(world, systemRunner) 后显示分层与读写组件。'; panel.append(note); return; }
  const summary = document.createElement('div'); summary.className = 'muted'; summary.style.marginBottom = '10px'; summary.textContent = `${schedule.systemCount} 个系统 · ${schedule.layerCount} 层 · 同层按注册顺序串行`; panel.append(summary);
  const layers = document.createElement('div'); layers.className = 'layers';
  for (const layer of schedule.layers) {
    const column = document.createElement('div'); column.className = 'layer'; const heading = document.createElement('div'); heading.className = 'layer-title'; heading.textContent = `Layer ${layer.index}`; column.append(heading);
    for (const system of layer.systems) {
      const node = document.createElement('div'); node.className = 'node'; const name = document.createElement('strong'); name.textContent = system.name; node.append(name);
      const details = document.createElement('small'); const short = list => list.map(t => t.split('.').pop()).join(', ');
      details.textContent = `Order ${system.order} · 读 ${short(system.reads) || '—'} · 写 ${short(system.writes) || '—'}`; node.append(details);
      if (system.orderBefore.length || system.orderAfter.length) { const order = document.createElement('small'); order.textContent = `显式顺序 before[${short(system.orderBefore)}] after[${short(system.orderAfter)}]`; node.append(order); }
      column.append(node);
    }
    layers.append(column);
  }
  panel.append(layers);
}
function renderTimeline() {
  const panel = $('timeline'); panel.replaceChildren(); const title = document.createElement('h2'); title.textContent = 'Job 时间线（最近一次发布采样）'; panel.append(title);
  const noteText = !jobs ? '等待采样的 Job 数据' : !jobs.enabled && jobs.sampleCount === 0 ? 'JobProfiler 未启用，无 Job 采样。启用后在宿主安全点发布以读取最近稳定采样。' : jobs.sampleCount === 0 ? '本帧没有 Job 采样' : `${jobs.sampleCount} 个 Job 样本 · 时间相对最早开始，悬停查看线程与类型`;
  if (!jobs || jobs.jobs.length === 0) { const note = document.createElement('div'); note.className = 'muted'; note.textContent = noteText; panel.append(note); return; }
  const summary = document.createElement('div'); summary.className = 'muted'; summary.style.marginBottom = '10px'; summary.textContent = noteText; panel.append(summary);
  let maxEnd = 0.0001; for (const job of jobs.jobs) maxEnd = Math.max(maxEnd, job.startMs + job.durationMs);
  const list = document.createElement('div'); list.className = 'jobs';
  for (const job of jobs.jobs.slice().sort((a, b) => a.startMs - b.startMs)) {
    const row = document.createElement('div'); row.className = 'job-row'; row.title = `${job.name} · ${job.kind} · thread ${job.thread} · start ${job.startMs.toFixed(3)} ms · duration ${job.durationMs.toFixed(3)} ms`;
    const name = document.createElement('div'); name.className = 'job-name'; name.textContent = job.name;
    const meta = document.createElement('div'); meta.className = 'job-meta'; meta.textContent = `${job.kind} · T${job.thread}`;
    const duration = document.createElement('div'); duration.className = 'job-meta'; duration.textContent = `${job.durationMs.toFixed(3)} ms`;
    const track = document.createElement('div'); track.className = 'job-track'; const bar = document.createElement('div'); bar.className = 'job-bar'; bar.dataset.kind = job.kind;
    bar.style.left = `${job.startMs / maxEnd * 100}%`; bar.style.width = `${Math.max(job.durationMs / maxEnd * 100, 0.5)}%`; track.append(bar);
    row.append(name, meta, duration, track); list.append(row);
  }
  panel.append(list);
}
function renderDetail() {
  const panel = $('detail'); panel.replaceChildren(); const title = document.createElement('h2'); title.textContent = '实体详情'; panel.append(title);
  const entity = current && selected ? current.entities.find(e => key(e) === selected) : null;
  if (!entity) { const note = document.createElement('div'); note.className = 'empty'; note.textContent = '从左侧选择一个实体查看组件与字段'; panel.append(note); return; }
  const identity = document.createElement('div'); identity.className = 'muted'; identity.textContent = `Entity id=${entity.id}, version=${entity.version} · ${entity.components.length} 个组件`; panel.append(identity);
  for (const c of entity.components) {
    const heading = document.createElement('h3'); heading.textContent = c.type; panel.append(heading);
    if (!c.fieldsAvailable || !c.fields) { const note = document.createElement('div'); note.className = 'muted'; note.textContent = '该组件没有可用的字段元数据（共享、关系或未生成 ComponentMeta）'; panel.append(note); continue; }
    const table = document.createElement('table'); const entries = Object.entries(c.fields);
    if (!entries.length) { const row = document.createElement('tr'); const cell = document.createElement('td'); cell.className = 'muted'; cell.textContent = '无字段'; row.append(cell); table.append(row); }
    for (const [name, value] of entries) { const row = document.createElement('tr'); const th = document.createElement('th'); th.textContent = name; const td = document.createElement('td'); td.textContent = text(value); row.append(th, td); table.append(row); }
    panel.append(table);
  }
}
function changedComponents(before, after) {
  const old = new Map(before.components.map(c => [c.type, JSON.stringify(c)]));
  const changed = [];
  for (const c of after.components) { if (!old.has(c.type)) changed.push('+' + c.type.split('.').pop()); else if (old.get(c.type) !== JSON.stringify(c)) changed.push('~' + c.type.split('.').pop()); }
  const now = new Set(after.components.map(c => c.type));
  for (const c of before.components) if (!now.has(c.type)) changed.push('-' + c.type.split('.').pop());
  return changed;
}
function renderDiff() {
  const panel = $('diff'); panel.replaceChildren(); const title = document.createElement('h2'); title.textContent = '快照对比'; panel.append(title);
  if (!baseline) { const note = document.createElement('div'); note.className = 'muted'; note.textContent = '当前未设置基线。点击“设为基线”对比后续刷新。'; panel.append(note); return; }
  if (!current) return;
  const oldMap = new Map(baseline.entities.map(e => [key(e), e])), newMap = new Map(current.entities.map(e => [key(e), e]));
  const added = [], removed = [], changed = [];
  for (const [k, e] of newMap) { if (!oldMap.has(k)) added.push(e); else { const delta = changedComponents(oldMap.get(k), e); if (delta.length) changed.push({ e, delta }); } }
  for (const [k, e] of oldMap) if (!newMap.has(k)) removed.push(e);
  const summary = document.createElement('div'); summary.className = 'muted'; summary.textContent = `基线 ${baseline.entityCount} → 当前 ${current.entityCount} · 新增 ${added.length} · 移除 ${removed.length} · 变更 ${changed.length}`; panel.append(summary);
  const list = document.createElement('ul');
  for (const e of added.slice(0, 50)) { const li = document.createElement('li'); li.textContent = `+ Entity ${e.id}:${e.version}`; list.append(li); }
  for (const e of removed.slice(0, 50)) { const li = document.createElement('li'); li.textContent = `- Entity ${e.id}:${e.version}`; list.append(li); }
  for (const item of changed.slice(0, 50)) { const li = document.createElement('li'); li.textContent = `~ Entity ${item.e.id}:${item.e.version} · ${item.delta.join(' ')}`; list.append(li); }
  if (list.children.length) panel.append(list);
  const total = added.length + removed.length + changed.length;
  if (total > 150) { const note = document.createElement('div'); note.className = 'muted'; note.textContent = `仅列出前 150 项变化（共 ${total} 项）`; panel.append(note); }
}
async function load() {
  if (loading) return; loading = true; $('refresh').disabled = true;
  try {
    const options = { cache: 'no-store', headers: { Accept: 'application/json' } };
    const token = new URLSearchParams(location.search).get('token') || '';
    const auth = token ? '?token=' + encodeURIComponent(token) : '';
    const [response, scheduleResponse, jobsResponse] = await Promise.all([fetch('world' + auth, options), fetch('schedule' + auth, options), fetch('jobs' + auth, options)]);
    if (!response.ok) { setStatus(response.status === 503 ? '尚未发布快照（503）' : `读取失败（HTTP ${response.status}）`, true); return; }
    if (!scheduleResponse.ok || !jobsResponse.ok) throw new Error(`诊断面读取失败（${scheduleResponse.status}/${jobsResponse.status}）`);
    const [data, scheduleData, jobsData] = await Promise.all([response.json(), scheduleResponse.json(), jobsResponse.json()]);
    if (!data || !Array.isArray(data.entities)) throw new Error('无效的快照格式');
    current = data; schedule = scheduleData; jobs = jobsData; if (selected && !data.entities.some(e => key(e) === selected)) selected = null;
    setStatus(`实体 ${data.entityCount} · 更新于 ${new Date().toLocaleTimeString()}`, false);
    renderList(); renderDetail(); renderGraph(); renderTimeline(); renderDiff(); refreshButtons();
  } catch (error) { setStatus('读取快照失败：' + error.message, true); }
  finally { loading = false; $('refresh').disabled = false; }
}
$('refresh').addEventListener('click', load);
$('search').addEventListener('input', renderList);
$('baseline').addEventListener('click', () => { if (!current) return; baseline = JSON.parse(JSON.stringify(current)); renderDiff(); refreshButtons(); });
$('clearBaseline').addEventListener('click', () => { baseline = null; renderDiff(); refreshButtons(); });
$('auto').addEventListener('change', () => { if (timer) clearInterval(timer); timer = null; if ($('auto').checked) { load(); timer = setInterval(load, 2000); } });
renderDetail(); renderDiff(); renderQuery([], ''); renderGraph(); renderTimeline(); load();
</script>
</body>
</html>
""");
    }
}
