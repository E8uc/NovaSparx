import assert from 'node:assert/strict';
import {compareBuilds} from './check-live-build.mjs';
const version='++Fortnite+Release-42.30-CL-58557680-Windows';
const rows=['Fortnite','Fortnite_Studio'].map((appName,i)=>({appName,labelName:'Live-Windows',fullBuild:version,
 downloadUrl:`https://fortnite-direct.dillycdn.com/manifests/id${i}.manifest`,id:`id${i}`,hash:'a'.repeat(40),size:100}));
const result=compareBuilds(rows,{fortniteBuild:version,manifestSources:{}});
const current={fortniteBuild:version,manifestSources:result.manifestSources};
assert.equal(compareBuilds(rows,current).changed,false,'Unchanged build requires no .NET compilation');
const newer=rows.map(x=>({...x,fullBuild:version.replace('58557680','58557681')}));
assert.equal(compareBuilds([...rows,...newer],current).changed,true);
assert.equal(compareBuilds(rows.map(x=>({...x,hash:'b'.repeat(40)})),current).changed,true,'Same CL with changed manifest still refreshes');
assert.throws(()=>compareBuilds([rows[0]],current),/unavailable/);
assert.throws(()=>compareBuilds([newer[0],rows[1]],current),/not coherent/);
assert.throws(()=>compareBuilds(rows.map(x=>({...x,downloadUrl:'https://unapproved.test/x.manifest'})),current),/Invalid/);
assert.equal(compareBuilds([...rows,...newer.map(x=>({...x,isBugBuild:true}))],current).changed,false,'Bug builds cannot activate a refresh');
console.log('Build preflight: unchanged/changed identities, mismatch, unavailable and invalid upstream metadata passed.');
const conflicting=rows.map(x=>({...x,hash:'b'.repeat(40)}));
assert.throws(()=>compareBuilds([...rows,...conflicting],current),/conflicting.*identity/i,'Same build with two unproven manifest identities must fail closed');
assert.throws(()=>compareBuilds([...conflicting,...rows],current),/conflicting.*identity/i,'Metadata order cannot select a different manifest');
