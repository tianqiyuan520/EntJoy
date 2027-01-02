// Requires Node 22+, a built tools/InspectorE2E Release output, and Edge/Chromium.
import { spawn } from 'node:child_process';
import { existsSync, mkdtempSync, readFileSync, rmSync } from 'node:fs';
import net from 'node:net';
import os from 'node:os';
import path from 'node:path';

const root = path.resolve(path.dirname(new URL(import.meta.url).pathname.replace(/^\/([A-Za-z]:)/, '$1')), '..', '..');
const harnessDll = path.join(root, 'tools', 'InspectorE2E', 'bin', 'Release', 'net8.0', 'InspectorE2E.dll');
const edgePath = process.env.EDGE_PATH || 'C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe';
if (!existsSync(harnessDll)) throw new Error(`Build InspectorE2E first: ${harnessDll}`);
if (!existsSync(edgePath)) throw new Error(`Edge/Chromium not found: ${edgePath}`);

const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));
const port = await new Promise((resolve, reject) => {
  const probe = net.createServer();
  probe.once('error', reject);
  probe.listen(0, '127.0.0.1', () => { const p = probe.address().port; probe.close(() => resolve(p)); });
});

let harness, edge;
let profile;
const stdout = { text: '', waiters: [] };
function feed(text) {
  stdout.text += text;
  for (const waiter of stdout.waiters) waiter();
}
async function waitOutput(fragment, timeoutMs = 10000) {
  const deadline = Date.now() + timeoutMs;
  while (!stdout.text.includes(fragment)) {
    if (Date.now() > deadline) throw new Error(`Harness timeout waiting for ${fragment}`);
    await new Promise(resolve => { stdout.waiters.push(resolve); setTimeout(resolve, 100); });
  }
  stdout.text = stdout.text.slice(stdout.text.indexOf(fragment) + fragment.length);
}
async function command(name) {
  stdout.text = '';
  harness.stdin.write(name + '\n');
  await waitOutput('PUBLISHED');
}

class Cdp {
  constructor(socket) {
    this.socket = socket; this.nextId = 0; this.pending = new Map();
    socket.addEventListener('message', event => {
      const message = JSON.parse(event.data);
      if (message.id && this.pending.has(message.id)) {
        const { resolve, reject } = this.pending.get(message.id); this.pending.delete(message.id);
        if (message.error) reject(new Error(message.error.message)); else resolve(message.result);
      }
    });
  }
  send(method, params = {}) {
    return new Promise((resolve, reject) => {
      const id = ++this.nextId; this.pending.set(id, { resolve, reject });
      this.socket.send(JSON.stringify({ id, method, params }));
    });
  }
  async evaluate(expression) {
    const result = await this.send('Runtime.evaluate', { expression, awaitPromise: true, returnByValue: true });
    if (result.exceptionDetails) throw new Error(result.exceptionDetails.text);
    return result.result.value;
  }
}

async function waitFor(check, label, timeoutMs = 10000) {
  const deadline = Date.now() + timeoutMs;
  while (Date.now() < deadline) {
    const value = await check();
    if (value) return value;
    await sleep(100);
  }
  throw new Error(`Timeout waiting for ${label}`);
}

try {
  harness = spawn('dotnet', [harnessDll, String(port)], { cwd: root, stdio: ['pipe', 'pipe', 'inherit'] });
  harness.stdout.on('data', data => feed(data.toString()));
  await waitOutput('READY');
  await waitOutput('INSPECTOR_TOKEN ');
  const token = stdout.text.split(/\r?\n/, 1)[0].trim();
  if (!token) throw new Error('Harness did not print an inspector token');
  stdout.text = '';

  profile = mkdtempSync(path.join(os.tmpdir(), 'entjoy-inspector-'));
  edge = spawn(edgePath, [
    '--headless=new', '--disable-gpu', '--no-first-run', '--no-default-browser-check', '--disable-extensions',
    '--remote-debugging-port=0', '--remote-allow-origins=*', `--user-data-dir=${profile}`,
    '--window-size=1280,1000', 'about:blank'
  ], { stdio: 'ignore' });
  const devtoolsFile = path.join(profile, 'DevToolsActivePort');
  const devtools = await waitFor(() => {
    if (!existsSync(devtoolsFile)) return null;
    const lines = readFileSync(devtoolsFile, 'utf8').trim().split(/\r?\n/);
    return lines.length >= 2 ? { port: Number(lines[0]), path: lines[1] } : null;
  }, 'DevToolsActivePort', 15000);
  const targets = await (await fetch(`http://127.0.0.1:${devtools.port}/json/list`)).json();
  const page = targets.find(target => target.type === 'page');
  if (!page) throw new Error('No browser page target');
  const socket = new WebSocket(page.webSocketDebuggerUrl);
  await new Promise((resolve, reject) => { socket.addEventListener('open', resolve, { once: true }); socket.addEventListener('error', reject, { once: true }); });
  const cdp = new Cdp(socket);
  await cdp.send('Page.enable'); await cdp.send('Runtime.enable');
  await cdp.send('Page.navigate', { url: `http://localhost:${port}/inspector?token=${encodeURIComponent(token)}` });
  await waitFor(async () => (await cdp.evaluate(`document.getElementById('status')?.textContent || ''`)).includes('尚未发布快照'), 'initial 503 status');
  console.log('PASS: Inspector page loads before publish and reports 503');
  const count = async selector => await cdp.evaluate(`document.querySelectorAll(${JSON.stringify(selector)}).length`);
  const text = async selector => await cdp.evaluate(`document.querySelector(${JSON.stringify(selector)})?.textContent || ''`);
  if (await count('#list .entity') !== 0) throw new Error('Entity list should be empty before publish');

  await command('INITIAL');
  await cdp.evaluate(`document.getElementById('refresh').click()`);
  await waitFor(async () => (await count('#list .entity')) === 2, 'two initial entities');
  if (!(await text('#status')).includes('实体 2')) throw new Error('Published status did not report two entities');
  const initialQuery = await text('#query');
  if (!initialQuery.includes('只读查询台') || !initialQuery.includes('命中 2 / 2 个实体')) throw new Error(`Query console summary missing: ${initialQuery}`);
  const graphText = await text('#graph');
  if (!graphText.includes('系统依赖图') || !graphText.includes('InspectorReadSystem') || !graphText.includes('InspectorWriteSystem') || !graphText.includes('2 个系统 · 2 层')) throw new Error(`System graph missing: ${graphText}`);
  console.log('PASS: Read-only query console and layered system dependency graph render published data');
  const timelineText = await text('#timeline');
  if (!timelineText.includes('Job 时间线') || !timelineText.includes('1 个 Job 样本') || !timelineText.includes('InspectorProbeJob') || await count('#timeline .job-row') < 1) throw new Error(`Job timeline sample missing: ${timelineText}`);
  console.log(`PASS: Job timeline renders a named profiler sample: ${timelineText}`);
  console.log('PASS: Manual refresh shows two published entities');

  await cdp.evaluate(`document.getElementById('search').value='20';document.getElementById('search').dispatchEvent(new Event('input',{bubbles:true}))`);
  const filterCount = await count('#list .entity');
  const filterText = await text('#list');
  if (filterCount !== 1 || !filterText.includes('Entity 1')) throw new Error(`Value filter did not isolate Entity 1: count=${filterCount} text=${filterText} world=${await cdp.evaluate("fetch('world?token=' + encodeURIComponent(" + JSON.stringify(token) + ")).then(r=>r.text())")}`);
  if (!(await text('#query')).includes('命中 1 / 2 个实体')) throw new Error('Query console did not update with filter');
  await cdp.evaluate(`document.getElementById('search').value='';document.getElementById('search').dispatchEvent(new Event('input',{bubbles:true}))`);
  if (await count('#list .entity') !== 2) throw new Error('Clearing filter did not restore both entities');
  console.log('PASS: Text/filter input narrows entities by displayed field values');

  await cdp.evaluate(`document.querySelector('#list .entity').click()`);
  await waitFor(async () => (await text('#detail')).includes('InspectorProbe') && (await text('#detail')).includes('Value10'), 'selected entity fields');
  console.log('PASS: Selecting an entity shows ComponentMeta fields and value');

  await cdp.evaluate(`document.getElementById('baseline').click()`);
  if (!(await text('#diff')).includes('基线 2 → 当前 2')) throw new Error('Baseline summary missing');
  await command('MUTATE1');
  await cdp.evaluate(`document.getElementById('refresh').click()`);
  await waitFor(async () => (await text('#diff')).includes('新增 1 · 移除 1 · 变更 1'), 'baseline diff after mutation');
  if (!(await text('#diff')).includes('InspectorProbe')) throw new Error('Diff does not identify changed component');
  await waitFor(async () => (await text('#detail')).includes('Value30'), 'updated selected entity value');
  console.log('PASS: Baseline snapshot compares added, removed and changed entities/components');

  await cdp.evaluate(`const a=document.getElementById('auto');a.checked=true;a.dispatchEvent(new Event('change',{bubbles:true}))`);
  await command('MUTATE2');
  await waitFor(async () => (await text('#detail')).includes('Value40'), 'automatic refresh value', 7000);
  if (!(await text('#status')).includes('实体 2')) throw new Error('Automatic refresh did not update status');
  console.log('PASS: Optional two-second auto refresh updates without clicking refresh');
  socket.close();
  console.log('PASS: browser Inspector end-to-end checks hold.');
} finally {
  try { if (harness && harness.exitCode === null) { harness.stdin.write('QUIT\n'); harness.kill(); } } catch {}
  try { if (edge && edge.exitCode === null) edge.kill(); } catch {}
  if (profile) { try { await sleep(300); rmSync(profile, { recursive: true, force: true }); } catch {} }
}
