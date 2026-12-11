import test from 'node:test';
import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import {randomUUID} from 'node:crypto';
import vm from 'node:vm';

const source = readFileSync(new URL('../src/Amplifier.Windows/WorkspaceRestart.js', import.meta.url), 'utf8');
const origin = 'https://computer.example', id = 'a'.repeat(32), request = 'b'.repeat(32);
function page({url = origin+'/', topLevel = true, viewId = id} = {}) {
  const events = new EventTarget(), messages = [];
  const context = vm.createContext({location:new URL(url), crypto:{randomUUID},
    addEventListener:events.addEventListener.bind(events), chrome:{webview:{postMessage:value => messages.push(JSON.parse(JSON.stringify(value)))}}});
  vm.runInContext('window=globalThis; top=globalThis;', context);
  if (!topLevel) context.top = {};
  vm.runInContext(`(${source})(${JSON.stringify(origin)},${JSON.stringify(viewId)});`, context);
  return {context, messages, events, bridge:context.__amplifierViewRestart};
}
const settled = () => new Promise(resolve => setImmediate(resolve));
function lifecycle(h, prepare) {
  const cancelled = [];
  h.context.amplifierViewLifecycle = {prepareRestart:prepare, cancelRestart:value => cancelled.push(value)};
  return cancelled;
}
function ready(viewId=id, requestId=request) { return {version:1,viewId,requestId,ready:true}; }

test('only the exact bound top-level workspace receives immutable view identity', () => {
  for (const options of [{url:'https://elsewhere.example/'}, {url:origin+'/login/'}, {url:origin+'/unrecognized'}, {topLevel:false}, {viewId:'not-an-id'}])
    assert.equal(page(options).bridge, undefined);
  const h = page();
  assert.deepEqual(JSON.parse(JSON.stringify(h.context.amplifierView)), {version:1,id,origin});
  assert.equal(Object.isFrozen(h.context.amplifierView), true);
  assert.equal(Object.getOwnPropertyDescriptor(h.context, 'amplifierView').writable, false);
  assert.equal(Object.getOwnPropertyDescriptor(h.context, 'amplifierView').configurable, false);
});
test('canonical sign-in admits only its authored lifecycle and never infers readiness from the route', async () => {
  const h=page({url:origin+'/login?next=%2F'});
  assert.ok(h.bridge);
  h.bridge.prepare(h.bridge.document,request); await settled();
  assert.equal(h.messages[0].ready,false); assert.equal(h.messages[0].reason,'not-ready');
  h.bridge.cancel(h.bridge.document,request);
  lifecycle(h,()=>ready());
  assert.equal(h.bridge.prepare(h.bridge.document,request),true); await settled();
  assert.equal(h.messages[1].ready,true);
});
test('canonical sign-in forwards its current input/submission refusal with no values', async () => {
  const h=page({url:origin+'/login'});
  lifecycle(h,()=>({...ready(),ready:false,reason:'local-effect',password:'never exported'}));
  h.bridge.prepare(h.bridge.document,request); await settled();
  assert.equal(h.messages[0].ready,false); assert.equal(h.messages[0].reason,'local-effect');
  assert.equal('password' in h.messages[0],false);
});
test('prepare waits for the existing owner and emits only a correlated receipt', async () => {
  const h=page(); let complete;
  const cancelled=lifecycle(h, value => {assert.equal(value,request); return new Promise(resolve => complete=resolve);});
  h.context.draft='kept private';
  assert.equal(h.bridge.prepare(h.bridge.document,request),true);
  await settled(); assert.equal(h.messages.length,0);
  complete({...ready(),draft:'never exported'}); await settled();
  assert.deepEqual(h.messages,[{type:'amplifier-view-restart',version:1,viewId:id,document:h.bridge.document,requestId:request,ready:true}]);
  assert.equal(h.context.draft,'kept private'); assert.equal(cancelled.length,0);
});
test('closed refusal codes survive without raw exceptions or browser content', async () => {
  for (const reason of ['unsaved-editor','storage-unavailable','local-effect']) {
    const h=page(); lifecycle(h, () => ({...ready(),ready:false,reason,detail:'private'}));
    h.bridge.prepare(h.bridge.document,request); await settled();
    assert.equal(h.messages[0].reason,reason); assert.equal(h.messages[0].ready,false);
    assert.equal('detail' in h.messages[0],false);
  }
  const h=page(); lifecycle(h, () => {throw new Error('private exception');});
  h.bridge.prepare(h.bridge.document,request); await settled();
  assert.equal(h.messages[0].reason,'preparation-failed');
  assert.equal(JSON.stringify(h.messages).includes('private'),false);
});
test('an unavailable or mismatched lifecycle refuses rather than assuming readiness', async () => {
  const absent=page(); absent.bridge.prepare(absent.bridge.document,request); await settled();
  assert.equal(absent.messages[0].reason,'not-ready');
  for (const reply of [ready('c'.repeat(32)),ready(id,'d'.repeat(32)),{...ready(),version:2},{...ready(),ready:'yes'}]) {
    const h=page(); lifecycle(h,()=>reply); h.bridge.prepare(h.bridge.document,request); await settled();
    assert.equal(h.messages[0].ready,false); assert.equal(h.messages[0].reason,'preparation-failed');
  }
});
test('cancel before invocation does not start preparation afterward', async () => {
  const h=page(); let prepared=0; const cancelled=lifecycle(h,()=>{prepared++;return ready();});
  h.bridge.prepare(h.bridge.document,request);
  assert.equal(h.bridge.cancel(h.bridge.document,request),true);
  await settled(); assert.equal(prepared,0); assert.equal(h.messages.length,0); assert.deepEqual(cancelled,[request]);
});
test('cancel resumes prepared or pending owners and drops their late readiness', async () => {
  const h=page(); let complete; const cancelled=lifecycle(h,()=>new Promise(resolve=>complete=resolve));
  h.bridge.prepare(h.bridge.document,request); await settled();
  assert.equal(h.bridge.cancel(h.bridge.document,'c'.repeat(32)),false);
  assert.equal(h.bridge.cancel(h.bridge.document,request),true);
  complete(ready()); await settled(); assert.equal(h.messages.length,0); assert.deepEqual(cancelled,[request]);
  const later='d'.repeat(32);
  lifecycle(h,()=>ready(id,later)); assert.equal(h.bridge.prepare(h.bridge.document,later),true); await settled();
  assert.equal(h.messages[0].requestId,later);
});
test('page departure cancels and changes document identity without replay on return', async () => {
  const h=page(); let complete; const cancelled=lifecycle(h,()=>new Promise(resolve=>complete=resolve));
  const document=h.bridge.document; h.bridge.prepare(document,request); await settled();
  h.events.dispatchEvent(new Event('pagehide'));
  complete(ready()); await settled();
  assert.notEqual(h.bridge.document,document); assert.equal(h.messages.length,0); assert.deepEqual(cancelled,[request]);
  assert.equal(h.bridge.prepare(document,'c'.repeat(32)),false);
});
test('duplicate, invalid and wrong-document requests do not invoke the web owner', async () => {
  const h=page(); let calls=0; lifecycle(h,()=>{calls++;return ready();});
  assert.equal(h.bridge.prepare('e'.repeat(32),request),false);
  assert.equal(h.bridge.prepare(h.bridge.document,'B'.repeat(32)),false);
  assert.equal(h.bridge.prepare(h.bridge.document,request),true);
  assert.equal(h.bridge.prepare(h.bridge.document,request),false);
  await settled(); assert.equal(calls,1); assert.equal(h.messages.length,1);
});
