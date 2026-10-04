import assert from 'node:assert/strict';
import fs from 'node:fs';
import vm from 'node:vm';
const worker=fs.readFileSync(new URL('./worker.js',import.meta.url),'utf8');
const relayStart=worker.indexOf('const relayAllowedHosts =');
assert.ok(relayStart >= 0, 'Worker relay and dispatch source must be available');
// The VM supplies dotnet; its module URL/import bootstrap runs only in a module Worker.
const source=worker.slice(relayStart);
let args, imports={};
const context={URL,Uint8Array,ArrayBuffer,Number,String,Error,JSON,atob,fetch:async()=>{},postMessage(){},location:{href:'https://example.org/worker.js?test=resolve-mesh-relay&path=real.uasset&toc=exact.utoc'},dotnet:{withDiagnosticTracing(){return this;},async create(){return {runMain:async(_,a)=>{args=a;return 0;},getConfig:()=>({mainAssemblyName:'probe'}),setModuleImports:(name,value)=>{imports[name]=value;}};}}};
await vm.runInNewContext(`(async()=>{${source}})()`,context);
assert.ok(args.includes('--resolve-mesh-path=real.uasset'),'Mesh mode must invoke the real mesh runtime');
assert.equal(typeof imports['mesh-view']?.render,'function');
console.log('Mesh Worker dispatch regression passed');
