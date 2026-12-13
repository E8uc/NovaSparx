import fs from 'node:fs';
import { pathToFileURL } from 'node:url';
const hosts=new Set(['fortnite-direct.dillycdn.com','stormforge.dillycdn.com']);
export function compareBuilds(records,current,wanted) {
  if(!Array.isArray(records)||!current?.manifestSources||!current.fortniteBuild)throw new Error('Complete current release identity is required');
  const selected={};
  for(const [family,app] of [['live','Fortnite'],['studio','Fortnite_Studio']]) {
    const candidates=records.filter(x=>x.appName===app&&(wanted?x.fullBuild===wanted:x.labelName==='Live-Windows'&&!x.isBugBuild))
      .filter(x=>/^\+\+Fortnite\+Release-\d+\.\d+-CL-\d+-Windows$/.test(x.fullBuild||''))
      .sort((a,b)=>Number(b.fullBuild.match(/-CL-(\d+)/)[1])-Number(a.fullBuild.match(/-CL-(\d+)/)[1])||
        (b.labelName==='Live-Windows')-(a.labelName==='Live-Windows')||(!b.isBugBuild)-(!a.isBugBuild));
    const row=candidates[0];
    if(!row)throw new Error('Current '+family+' Windows build is unavailable');
    const url=new URL(row.downloadUrl);
    const latestCl=Number(row.fullBuild.match(/-CL-(\d+)/)[1]);
    if(!wanted&&candidates.some(x=>Number(x.fullBuild.match(/-CL-(\d+)/)[1])===latestCl&&
      (['id','fullBuild','hash','size'].some(key=>x[key]!==row[key])||new URL(x.downloadUrl).href!==url.href)))
      throw new Error('Conflicting '+family+' manifest identity at latest CL');
    if(url.protocol!=='https:'||!hosts.has(url.hostname)||url.username||url.password||!url.pathname.endsWith('.manifest')||
      !/^[a-f0-9]{40}$/i.test(row.hash||'')||!Number.isSafeInteger(row.size)||row.size<32||row.size>64*1024*1024||!row.id)
      throw new Error('Invalid '+family+' manifest identity');
    selected[family]={url:url.href,id:row.id,fullBuild:row.fullBuild,hash:row.hash,size:row.size};
  }
  if(selected.live.fullBuild!==selected.studio.fullBuild)throw new Error('Live/Studio builds are not coherent');
  const changed=selected.live.fullBuild!==current.fortniteBuild||Object.entries(selected).some(([family,value])=>
    ['url','id','fullBuild','hash','size'].some(key=>value[key]!==current.manifestSources[family]?.[key]));
  return {schema:'novasparx.build-preflight.v1',changed,fortniteBuild:selected.live.fullBuild,manifestSources:selected};
}
if(process.argv[1]&&import.meta.url===pathToFileURL(process.argv[1]).href) {
  try {
    const at=process.argv.indexOf('--current');
    if(at<0||!process.argv[at+1])throw new Error('Usage: node check-live-build.mjs --current complete-release.json');
    const current=JSON.parse(fs.readFileSync(process.argv[at+1],'utf8'));
    const response=await fetch('https://export-service-new.dillyapis.com/v1/manifests',{signal:AbortSignal.timeout(30000)});
    if(!response.ok)throw new Error('Build metadata HTTP '+response.status);
    const reader=response.body.getReader(),parts=[];let size=0;
    try { for(;;){const {done,value}=await reader.read();if(done)break;size+=value.byteLength;if(size>4*1024*1024)throw new Error('Build metadata exceeds4MiB');parts.push(value);} }
    catch(error){await reader.cancel().catch(()=>{});throw error;}
    const records=JSON.parse(Buffer.concat(parts).toString('utf8'));
    const wantedAt=process.argv.indexOf('--build');
    const result=compareBuilds(records,current,wantedAt>0?process.argv[wantedAt+1]:undefined);console.log(JSON.stringify(result));
    process.exitCode=result.changed?10:0;
  }catch(error){console.error('Build preflight failed: '+error.message);process.exitCode=1;}
}
