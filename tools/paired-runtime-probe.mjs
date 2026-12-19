import { execFileSync } from 'node:child_process';
import { readFileSync, writeFileSync } from 'node:fs';
const out = 'tests/out/compile-bench';
const scenarios = ['churn','collections','strings','tree','bigdrop'];
const variants = ['baseline','candidate'];
const median = v => { const a=[...v].sort((x,y)=>x-y); return (a[(a.length-1)>>1]+a[a.length>>1])/2; };
const result = {};
const run = (wasm,args=[],flags=[]) => execFileSync(process.execPath,[...flags,'host/run.mjs',wasm,'--',...args],{encoding:'utf8',timeout:120000,maxBuffer:1<<25});
const sizes = f => {
  const b=readFileSync(f);
  if(b.readUInt32LE(0)!==0x6d736100) throw Error(f);
  let i=8; const sections={};
  while(i<b.length) {
    const base=i, id=b[i++]; let n=0,shift=0,x;
    do { x=b[i++]; n+=(x&127)*2**shift; shift+=7; if(shift>35 || i>b.length) throw Error('section size'); } while(x&128);
    if(i+n>b.length) throw Error('short section');
    sections[id]=(sections[id]??0)+(i+n-base); i+=n;
  }
  return { bytes:b.length, sections };
};
for(const p of ['hello','bench','frames']) {
  const rows = result[p] = {};
  const files=Object.fromEntries(variants.map(v=>[v,out+'/'+p+'-'+v+'.wasm']));
  console.log(p,JSON.stringify(Object.fromEntries(variants.map(v=>[v,sizes(files[v])]))));
  for(const scenario of p==='frames'?scenarios:['']) {
    const data = rows[scenario] = {baseline:[],candidate:[]};
    for(const [i,v] of ['baseline','candidate','candidate','baseline','baseline','candidate','candidate','baseline'].entries()) {
      if(p==='hello') {
        if(i>1)break;
        data[v].push(run(files[v]).trim());
      } else if(p==='bench') {
        const t=run(files[v]); const matches=[...t.matchAll(/^bench (\S+) best_us=(\d+) first_us=(\d+) check=(-?\d+)/gm)];
        if(matches.length!==new Set(matches.map(m=>m[1])).size || matches.length<8) throw Error('missing benchmark output');
        data[v].push(Object.fromEntries(matches.map(m=>[m[1],{best:+m[2],first:+m[3],check:m[4]}])));
      } else {
        const t=run(files[v],[scenario],['--min-semi-space-size=32','--max-semi-space-size=32']);
        const line=t.split('\n').find(s=>s.startsWith('frames '+scenario+' '));
        const check=t.split('\n').find(s=>s.startsWith('check '+scenario+' '))?.trim();
        const a=line?.split(' ').at(-1).split(',').map(Number).sort((x,y)=>x-y);
        if(!check||a?.length!==6000||!a.every(x=>Number.isFinite(x)&&x>=0)) throw Error('missing frame output '+scenario);
        data[v].push({median:a[3000],p99:a[5940],p999:a[5994],worst:a[5999],check});
      }
    }
    if(p==='hello') {
      if(new Set(data.baseline.concat(data.candidate)).size!==1) throw Error('hello differs');
    } else if(p==='bench') {
      for(const k of Object.keys(data.baseline[0])) {
        const vals=data.baseline.concat(data.candidate).map(x=>x[k]?.check);
        if(vals.includes(undefined)||new Set(vals).size!==1) throw Error('checksum differs for '+k);
        const med=v=>median(data[v].map(x=>x[k].best));
        console.log(k,med('baseline'),med('candidate'),(med('candidate')/med('baseline')).toFixed(3));
      }
    } else {
      if(new Set(data.baseline.concat(data.candidate).map(x=>x.check)).size!==1) throw Error('checksum differs for '+scenario);
      const med=(v,k)=>median(data[v].map(x=>x[k]));
      console.log(scenario,JSON.stringify(Object.fromEntries(['median','p99','p999','worst'].map(k=>[k,{baseline:med('baseline',k),candidate:med('candidate',k),ratio:med('candidate',k)/med('baseline',k)}]))));
    }
  }
}
writeFileSync(process.argv[2],JSON.stringify(result,null,2));
