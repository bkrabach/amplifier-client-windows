import test from 'node:test';
import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import {randomUUID} from 'node:crypto';
import vm from 'node:vm';

const source=readFileSync(new URL('../src/Amplifier.Windows/WorkspaceChatLaunch.js',import.meta.url),'utf8');
const origin='https://computer.example';
const target=id=>`${origin}/?chat=${encodeURIComponent(id)}`;

function page({url=origin+'/',nativeQueue,topLevel=true,boundOrigin=origin}={}) {
 const events=new EventTarget();
 const context=vm.createContext({URL,URLSearchParams,crypto:{randomUUID},location:new URL(url),
  addEventListener:events.addEventListener.bind(events),removeEventListener:events.removeEventListener.bind(events),
  dispatchEvent:events.dispatchEvent.bind(events)});
 vm.runInContext('window=globalThis; top=globalThis;',context);
 if(!topLevel)context.top={};
 if(nativeQueue)context.launchQueue=nativeQueue;
 vm.runInContext(`(${source})(${JSON.stringify(boundOrigin)});`,context);
 return {context,queue:context.launchQueue,bridge:context.__amplifierChatLaunch};
}

test('an absent launch API supplies URL-only handoff without changing the page',()=>{
 const h=page({url:origin+'/?keep=yes#canvas'}),received=[];
 h.context.draft='unsent input';
 h.queue.setConsumer(params=>received.push(params));
 assert.equal(h.bridge.offer(h.bridge.document,1,target('owned chat')),true);
 assert.deepEqual(received.map(params=>params.targetURL),[origin+'/?keep=yes#canvas',target('owned chat')]);
 assert.deepEqual(Object.keys(received[0]),['targetURL']);
 assert.equal(Object.isFrozen(received[0]),true);
 assert.equal(h.context.location.href,origin+'/?keep=yes#canvas');
 assert.equal(h.context.draft,'unsent input');
});

test('an existing native queue keeps identity, native delivery, receiver and return semantics',()=>{
 const calls=[],received=[],result={native:'result'};
 const native={
  existingCapability:'kept',
  setConsumer(callback) {
   calls.push({receiver:this,callback});
   callback({targetURL:target('native launch'),native:true});
   return result;
  }
 };
 const h=page({nativeQueue:native});
 const consumer=params=>received.push(params);
 assert.equal(h.queue,native);
 assert.equal(h.queue.existingCapability,'kept');
 assert.equal(h.queue.setConsumer(consumer),result);
 assert.equal(calls.length,1);
 assert.equal(calls[0].receiver,native);
 assert.equal(typeof calls[0].callback,'function');
 assert.equal(received[0].native,true);
 assert.equal(h.bridge.offer(h.bridge.document,1,target('host launch')),true);
 assert.deepEqual(received.map(params=>params.targetURL),[target('native launch'),target('host launch')]);
 assert.equal(calls.length,1);
});

test('native events after registration pass their original parameters to the consumer',()=>{
 let forward;
 const native={setConsumer(callback){forward=callback;}},received=[];
 const h=page({nativeQueue:native});
 h.queue.setConsumer(params=>received.push(params));
 const later={targetURL:target('native later'),files:[{name:'native file'}]};
 forward(later);
 assert.deepEqual(received.map(params=>params.targetURL),[origin+'/',target('native later')]);
 assert.equal(received[1],later);
});

test('a delayed native startup duplicate cannot retarget a newer host launch',()=>{
 const initial=target('cold');
 let forward;
 const native={setConsumer(callback){forward=callback;}},received=[];
 const h=page({url:initial,nativeQueue:native});
 h.queue.setConsumer(params=>received.push(params));
 assert.deepEqual(received.map(params=>params.targetURL),[initial]);
 h.bridge.offer(h.bridge.document,1,target('warm'));
 const delayed={targetURL:initial,files:[]};
 forward(delayed);
 assert.deepEqual(received.map(params=>params.targetURL),[initial,target('warm')]);
 const later={targetURL:initial,files:[]};
 forward(later);
 assert.deepEqual(received.map(params=>params.targetURL),[initial,target('warm'),initial]);
 assert.equal(received[2],later);
});

test('a first native launch carrying files is preserved even when its URL matches startup',()=>{
 const initial=target('cold');
 let forward;
 const native={setConsumer(callback){forward=callback;}},received=[];
 const h=page({url:initial,nativeQueue:native});
 h.queue.setConsumer(params=>received.push(params));
 h.bridge.offer(h.bridge.document,1,target('warm'));
 const fileLaunch={targetURL:initial,files:[{name:'native file'}]};
 forward(fileLaunch);
 assert.equal(received[2],fileLaunch);
 const later={targetURL:initial,files:[]};
 forward(later);
 assert.equal(received[3],later);
 assert.deepEqual(received.map(params=>params.targetURL),[initial,target('warm'),initial,initial]);
});

test('initial launch receipt prevents a later warm return to the cold chat being ignored',()=>{
 const initial=target('cold'),h=page({url:initial}),selected=['cold'];
 let firstLaunch=true;
 h.queue.setConsumer(params=>{
  const duplicate=firstLaunch&&params.targetURL===initial;
  firstLaunch=false;
  if(!duplicate)selected.push(new URL(params.targetURL).searchParams.get('chat'));
 });
 assert.deepEqual(selected,['cold']);
 selected.push('another chat'); // Ordinary user navigation after the cold open.
 h.bridge.offer(h.bridge.document,1,initial);
 assert.deepEqual(selected,['cold','another chat','cold']);
});

test('a native registration refusal propagates unchanged without replacing its previous consumer',()=>{
 const refusal=new Error('Synthetic native refusal'),first=[],second=[];
 let refuse=false;
 const native={setConsumer(){if(refuse)throw refusal;}};
 const h=page({nativeQueue:native});
 h.queue.setConsumer(params=>first.push(params.targetURL));
 refuse=true;
 assert.throws(()=>h.queue.setConsumer(params=>second.push(params.targetURL)),error=>error===refusal);
 h.bridge.offer(h.bridge.document,1,target('after refusal'));
 assert.deepEqual(first,[origin+'/',target('after refusal')]);
 assert.deepEqual(second,[]);
});

test('only the latest pre-consumer target is handed off and consumer replacement does not replay it',()=>{
 const h=page(),first=[],second=[];
 h.bridge.offer(h.bridge.document,1,target('first'));
 h.bridge.offer(h.bridge.document,2,target('latest'));
 h.queue.setConsumer(params=>first.push(params.targetURL));
 assert.deepEqual(first,[origin+'/',target('latest')]);
 h.queue.setConsumer(params=>second.push(params.targetURL));
 assert.deepEqual(second,[]);
 h.bridge.offer(h.bridge.document,3,target('next'));
 assert.deepEqual(first,[origin+'/',target('latest')]);
 assert.deepEqual(second,[target('next')]);
});

test('switch cancellation clears a target awaiting its consumer and rejects delayed older offers',()=>{
 const h=page(),received=[];
 h.bridge.offer(h.bridge.document,2,target('before switch'));
 assert.equal(h.bridge.cancel(h.bridge.document,3),true);
 assert.equal(h.bridge.offer(h.bridge.document,2,target('late delivery')),false);
 h.queue.setConsumer(params=>received.push(params.targetURL));
 assert.deepEqual(received,[origin+'/']);
 assert.equal(h.bridge.offer(h.bridge.document,4,target('explicit new activation')),true);
 assert.deepEqual(received,[origin+'/',target('explicit new activation')]);
});

test('leaving a document drops queued work and invalidates deliveries captured before pagehide',()=>{
 const h=page(),received=[],oldDocument=h.bridge.document;
 h.bridge.offer(oldDocument,1,target('before leaving'));
 h.context.dispatchEvent(new Event('pagehide'));
 const returnedDocument=h.bridge.document;
 assert.notEqual(returnedDocument,oldDocument);
 h.queue.setConsumer(params=>received.push(params.targetURL));
 assert.deepEqual(received,[origin+'/']);
 assert.equal(h.bridge.offer(oldDocument,2,target('late old document')),false);
 assert.equal(h.bridge.cancel(oldDocument,2),false);
 assert.equal(h.bridge.offer(returnedDocument,2,target('explicit after return')),true);
 assert.deepEqual(received,[origin+'/',target('explicit after return')]);
});

test('same-revision cancellation can revoke queued work but duplicate offers cannot replay it',()=>{
 const h=page(),received=[];
 h.bridge.offer(h.bridge.document,1,target('queued'));
 assert.equal(h.bridge.cancel(h.bridge.document,1),true);
 h.queue.setConsumer(params=>received.push(params.targetURL));
 assert.deepEqual(received,[origin+'/']);
 assert.equal(h.bridge.offer(h.bridge.document,1,target('duplicate canceled')),false);
 h.bridge.offer(h.bridge.document,2,target('accepted'));
 assert.equal(h.bridge.offer(h.bridge.document,2,target('duplicate accepted')),false);
 assert.deepEqual(received,[origin+'/',target('accepted')]);
});

test('a different document and malformed or stale revisions cannot alter pending work',()=>{
 const h=page(),other=page(),received=[];
 assert.notEqual(h.bridge.document,other.bridge.document);
 h.bridge.offer(h.bridge.document,3,target('kept'));
 for(const revision of [0,-1,2,NaN,Infinity,3.5,'4',Number.MAX_SAFE_INTEGER+1]) {
  assert.equal(h.bridge.offer(h.bridge.document,revision,target('wrong revision')),false);
  assert.equal(h.bridge.cancel(h.bridge.document,revision),false);
 }
 assert.equal(h.bridge.offer(other.bridge.document,4,target('other document')),false);
 assert.equal(h.bridge.cancel(other.bridge.document,4),false);
 h.queue.setConsumer(params=>received.push(params.targetURL));
 assert.deepEqual(received,[origin+'/',target('kept')]);
});

test('a throwing consumer is not replayed by later registration or an identical offer',()=>{
 const h=page(),failure=new Error('Synthetic consumer refusal');
 let calls=0;
 h.queue.setConsumer(params=>{if(params.targetURL!==origin+'/'){calls++;throw failure;}});
 assert.throws(()=>h.bridge.offer(h.bridge.document,1,target('failed once')),error=>error===failure);
 h.queue.setConsumer(()=>calls++);
 assert.equal(h.bridge.offer(h.bridge.document,1,target('failed once')),false);
 assert.equal(calls,1);
 h.bridge.offer(h.bridge.document,2,target('new activation'));
 assert.equal(calls,2);
});

test('a queued callback failure is consumed once when the consumer first registers',()=>{
 const h=page(),failure=new Error('Synthetic deferred refusal');
 let calls=0;
 h.bridge.offer(h.bridge.document,1,target('queued'));
 assert.throws(()=>h.queue.setConsumer(params=>{if(params.targetURL!==origin+'/'){calls++;throw failure;}}),error=>error===failure);
 h.queue.setConsumer(()=>calls++);
 assert.equal(calls,1);
});

test('Settings and chat share the same latest URL intent and never reload the document',()=>{
 const h=page(),received=[],location=h.context.location;
 const root=origin+'/?settings';
 h.bridge.offer(h.bridge.document,1,target('old chat'));
 h.bridge.offer(h.bridge.document,2,root);
 h.queue.setConsumer(params=>received.push(params.targetURL));
 assert.deepEqual(received,[origin+'/',root]);
 for(const [index,page] of ['chat-input','ai-connections','computers','appearance','updates','privacy'].entries())
  assert.equal(h.bridge.offer(h.bridge.document,3+index,origin+'/?settings='+page),true);
 assert.equal(h.context.location,location);
 assert.equal(h.context.location.href,origin+'/');
 assert.equal(h.bridge.offer(h.bridge.document,9,target('back to chat')),true);
 assert.equal(received.at(-1),target('back to chat'));
});

test('Settings handoff rejection and page retirement cannot replay a consumed navigation',()=>{
 const h=page(),received=[];
 h.queue.setConsumer(params=>received.push(params.targetURL));
 const document=h.bridge.document,url=origin+'/?settings=appearance';
 h.bridge.offer(document,1,url);
 assert.equal(h.bridge.offer(document,1,url),false);
 h.context.dispatchEvent(new Event('pagehide'));
 assert.equal(h.bridge.offer(document,2,url),false);
 h.queue.setConsumer(params=>received.push(params.targetURL));
 assert.deepEqual(received,[origin+'/',url]);
});

test('foreign, credential-bearing, command-bearing and malformed destinations are refused',()=>{
 const h=page(),received=[];
 h.queue.setConsumer(params=>received.push(params.targetURL));
 const refused=[
  'not a URL','javascript:alert(1)',origin+'/',origin+'/?chat=',
  'https://other.example/?chat=one','http://computer.example/?chat=one',
  'https://computer.example:444/?chat=one','https://user:password@computer.example/?chat=one',
  origin+'/other?chat=one',origin+'/?chat=one#redirect',
  origin+'/?chat=one&chat=two',origin+'/?chat=one&action=conversation.send',
  origin+'/?action=conversation.send',target('x'.repeat(201)),target('bad\x00'),target('bad\x7f'),
  origin+'/?settings=general',origin+'/?settings=ai',origin+'/?settings=unknown',
  origin+'/?settings&settings=updates',origin+'/?chat=one&settings=updates',
  origin+'/?settings=updates&action=start',origin+'/?settings=updates#private',
  'https://other.example/?settings',origin+'/other?settings',
  'https://user:password@computer.example/?settings=privacy'
 ];
 for(const url of refused)assert.equal(h.bridge.offer(h.bridge.document,1,url),false,url);
 assert.deepEqual(received,[origin+'/']);
 assert.equal(h.bridge.offer(h.bridge.document,1,target('/odd & name?#')),true);
 assert.equal(h.bridge.offer(h.bridge.document,2,target('x'.repeat(200))),true);
 assert.deepEqual(received,[origin+'/',target('/odd & name?#'),target('x'.repeat(200))]);
});

test('subframes, other origins and login documents receive no host launch adapter',()=>{
 for(const options of [{topLevel:false},{url:'https://other.example/'},{url:origin+'/login'}]) {
  const native={setConsumer(){}};
  const original=native.setConsumer,h=page({...options,nativeQueue:native});
  assert.equal(h.bridge,undefined);
  assert.equal(h.queue,native);
  assert.equal(h.queue.setConsumer,original);
 }
});

test('an invalid consumer is refused without losing the pending target',()=>{
 const h=page(),received=[];
 h.bridge.offer(h.bridge.document,1,target('pending'));
 for(const value of [null,undefined,{},'callback'])
  assert.throws(()=>h.queue.setConsumer(value),error=>error.name==='TypeError');
 h.queue.setConsumer(params=>received.push(params.targetURL));
 assert.deepEqual(received,[origin+'/',target('pending')]);
});
