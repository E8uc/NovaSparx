import assert from 'node:assert/strict';
import fs from 'node:fs';
export async function proveMesh(page, manifestUrl, chunkBase) {
  const reference=JSON.parse(fs.readFileSync('mesh-reference.json','utf8'));
  const actual=await page.evaluate(async ({reference,manifestUrl,chunkBase})=>{
    return await new Promise((resolve,reject)=>{
      const url=new URL('/worker.js',location.href);
      for(const [k,v] of Object.entries({test:'resolve-mesh-relay',path:reference.path.toLowerCase(),toc:reference.containerToc,manifest:manifestUrl,chunkBase,relay:new URL('/edge/range',location.href).href})) url.searchParams.set(k,v);
      const worker=new Worker(url,{type:'module'});
      let geometry=null;
      const finish=(error,value)=>{clearTimeout(timer);worker.terminate();error?reject(error):resolve(value);};
      const timer=setTimeout(()=>finish(new Error('Mesh Worker timed out')),180000);
      worker.onerror=e=>finish(new Error(e.message));
      worker.onmessage=async ({data:m})=>{
        if(m.type==='error')return finish(new Error(m.error));
        if(m.type==='mesh'){
          if(geometry)return finish(new Error('Duplicate Mesh frame'));
          geometry=m;return;
        }
        if(m.type==='done'){
          try{
            if(m.exitCode!==0||!geometry)throw new Error('Mesh Worker completed without geometry');
            const hash=async bytes=>Array.from(new Uint8Array(await crypto.subtle.digest('SHA-256',bytes)),x=>x.toString(16).padStart(2,'0')).join('').toUpperCase();
            finish(null,{path:geometry.path,lodIndex:geometry.lodIndex,vertexCount:geometry.positions.byteLength/12,indexCount:geometry.indices.byteLength/4,
              positionsSha256:await hash(geometry.positions),indicesSha256:await hash(geometry.indices),uv0Sha256:await hash(geometry.uv0),materialSlots:geometry.materialSlotCount});
          }catch(e){finish(e);}
        }
      };
    });
  },{reference,manifestUrl,chunkBase});
  for(const key of ['path','lodIndex','vertexCount','indexCount','positionsSha256','indicesSha256','uv0Sha256','materialSlots'])assert.equal(actual[key],reference[key],key);
  console.log('REAL_MESH_WORKER_PROVEN',JSON.stringify(actual));
  return actual;
}
