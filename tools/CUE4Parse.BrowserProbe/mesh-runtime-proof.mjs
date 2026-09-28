import assert from 'node:assert/strict';
import fs from 'node:fs';
export async function proveMesh(page, manifestUrl, chunkBase) {
  const reference=JSON.parse(fs.readFileSync('mesh-reference.json','utf8'));
  await page.addScriptTag({url:'/mesh-renderer.js'});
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
          geometry=m;globalThis.meshProofGeometry=m;return;
        }
        if(m.type==='done'){
          try{
            if(m.exitCode!==0||!geometry)throw new Error('Mesh Worker completed without geometry');
            const hash=async bytes=>Array.from(new Uint8Array(await crypto.subtle.digest('SHA-256',bytes)),x=>x.toString(16).padStart(2,'0')).join('').toUpperCase();
            finish(null,{path:geometry.path,lodIndex:geometry.lodIndex,vertexCount:geometry.positions.byteLength/12,indexCount:geometry.indices.byteLength/4,
              positionsSha256:await hash(geometry.positions),indicesSha256:await hash(geometry.indices),uv0Sha256:await hash(geometry.uv0),
              materialSlots:geometry.materialSlotCount,materialPaths:geometry.materialPaths,materialMetadata:geometry.materialMetadata});
          }catch(e){finish(e);}
        }
      };
    });
  },{reference,manifestUrl,chunkBase});
  for(const key of ['path','lodIndex','vertexCount','indexCount','positionsSha256','indicesSha256','uv0Sha256','materialSlots'])assert.equal(actual[key],reference[key],key);
  assert.deepEqual(actual.materialPaths,reference.materialPaths,'materialPaths');
  assert.equal(actual.materialPaths.length,actual.materialSlots,'material path count');
  assert.ok(actual.materialPaths.some(Boolean),'Mesh has no resolved material path');
  assert.deepEqual(actual.materialMetadata,reference.materialMetadata,'materialMetadata');
  assert.equal(actual.materialMetadata.length,actual.materialSlots,'material metadata count');
  assert.ok(actual.materialMetadata.every(material => material.exportType === 'MaterialInstanceConstant'),'Unexpected Mesh material type');
  assert.ok(actual.materialMetadata.some(material =>
    material.textureParameters.length + material.vectorParameters.length + material.scalarParameters.length > 0
  ),'Mesh material exposed no local parameters');

  const texturePaths = actual.materialMetadata
    .flatMap(material => material.textureParameters || [])
    .map(parameter => parameter.path || '')
    .filter(Boolean);

  assert.ok(texturePaths.length > 0,'Mesh material exposed no resolved Texture path');
  assert.ok(texturePaths.every(value => value.length <= 1024),'Mesh Texture path exceeded browser budget');
  actual.texturePaths = texturePaths;
  const rendered=await page.evaluate(async()=>{
    const m=globalThis.meshProofGeometry;
    const result=await window.NovaSparxRenderer.render({
      geometry:{positions:new Float32Array(m.positions),indices:new Uint32Array(m.indices),uv0:new Float32Array(m.uv0)},
      sections:m.sections.map(s=>({...s,indexCount:s.numTriangles*3})),
      materials:[],metadata:{materialFidelity:'geometry-only; materials not resolved'}
    },{size:512});
    const url=URL.createObjectURL(result.blob);
    const image=new Image();image.id='mesh-proof';image.src=url;document.body.append(image);
    await image.decode();URL.revokeObjectURL(url);
    const canvas=document.createElement('canvas');canvas.width=512;canvas.height=512;
    const ctx=canvas.getContext('2d');ctx.drawImage(image,0,0);
    const pixels=ctx.getImageData(0,0,512,512).data;
    const shades=new Set();for(let i=0;i<pixels.length;i+=4)shades.add(pixels[i]+','+pixels[i+1]+','+pixels[i+2]+','+pixels[i+3]);
    delete globalThis.meshProofGeometry;
    return {width:image.naturalWidth,height:image.naturalHeight,triangleCount:result.triangleCount,textured:result.textured,distinctColors:shades.size};
  });
  assert.equal(rendered.triangleCount,reference.indexCount/3);
  assert.equal(rendered.width,512);assert.equal(rendered.height,512);
  assert.ok(rendered.distinctColors>8,'Rendered Mesh is blank');
  await page.locator('#mesh-proof').screenshot({path:'real-mesh-geometry.png'});
  actual.rendered=rendered;
  console.log('REAL_MESH_WORKER_PROVEN' ,JSON.stringify(actual));
  return actual;
}
