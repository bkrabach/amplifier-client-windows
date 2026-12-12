import test from 'node:test';
import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import {randomUUID} from 'node:crypto';
import vm from 'node:vm';

const source = readFileSync(new URL('../src/Amplifier.Windows/WorkspaceSettings.js', import.meta.url), 'utf8');
const origin = 'https://computer.example';
function page(url = origin+'/', top = true, path = '/') {
  const events = new EventTarget(), webview = new EventTarget(), messages = [];
  webview.postMessage = value => messages.push(JSON.parse(JSON.stringify(value)));
  const context = vm.createContext({location:new URL(url), crypto:{randomUUID}, Event,
    addEventListener:events.addEventListener.bind(events), dispatchEvent:events.dispatchEvent.bind(events),
    chrome:{webview}});
  vm.runInContext('window=globalThis; top=globalThis;', context);
  if (!top) context.top = {};
  vm.runInContext(`(${source})(${JSON.stringify(origin)}, ${JSON.stringify(path)});`, context);
  function reply(data) { webview.dispatchEvent(Object.assign(new Event('message'),{data})); }
  return {context, messages, events, reply, api:context.amplifierSettings};
}

test('only the captured top-level document receives the Settings adapter', () => {
  for (const url of ['https://other.example/', origin+'/login/', origin+'/native-settings.html'])
    assert.equal(page(url).api,undefined);
  assert.equal(page(origin+'/', false).api,undefined);
  assert.equal(page(origin+'/native-settings.html?settings=general',true,'/native-settings.html').api.version,1);
  assert.ok(Object.isFrozen(page().api));
});

test('read, change and response messages stay with one request and document',async () => {
  const {api,reply,messages,events} = page();
  let changes=0;
  events.addEventListener('amplifier-settings-changed',()=>changes++);
  const first=api.read(), next=api.perform('preference',{revision:1,key:'tempoEnabled',value:true});
  const [a,b]=messages;
  assert.equal(a.action,'read');
  assert.deepEqual(b.args,{revision:1,key:'tempoEnabled',value:true});
  assert.notEqual(a.request,b.request);
  reply({...a, document:randomUUID(), snapshot:{revision:0}});
  reply({...a, type:'other', snapshot:{revision:0}});
  reply({...b, snapshot:{revision:2}});
  reply({...a, snapshot:{revision:1}});
  assert.equal((await first).revision,1);
  assert.equal((await next).revision,2);
  reply({...a,changed:true});
  assert.equal(changes,1);
  const refused=api.perform('update-check',{revision:1});
  reply({...messages.at(-1),snapshot:null});
  await assert.rejects(refused,/Settings changed/);
  assert.equal(messages.length,3);
});

test('leaving the document cancels pending replies and never replays an action', async () => {
  const {api,reply,messages,events}=page();
  const action=api.perform('update-install',{revision:1});
  events.dispatchEvent(new Event('pagehide'));
  await assert.rejects(action,/Settings closed/);
  const read=api.read();
  assert.notEqual(messages[0].document,messages[1].document);
  reply({...messages[0],snapshot:{revision:1}});
  reply({...messages[1],snapshot:{revision:2}});
  assert.equal((await read).revision,2);
  assert.equal(messages.length,2);
});

test('a retained workspace refreshes exactly once on return and ignores the previous visit', async () => {
  const {context, events, api, reply, messages} = page();
  let refreshes = 0;
  events.addEventListener('amplifier-settings-changed', () => refreshes++);
  const old = api.read();
  context.amplifierWindow = null;
  events.dispatchEvent(new Event('amplifier-window-changed'));
  await assert.rejects(old, /Settings closed/);
  context.amplifierWindow = {};
  events.dispatchEvent(new Event('amplifier-window-changed'));
  events.dispatchEvent(new Event('amplifier-window-changed'));
  reply({...messages[0],changed:true});
  assert.equal(refreshes,1);
  assert.equal(messages.length,1);
});
