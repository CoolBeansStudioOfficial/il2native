import { execFileSync } from 'node:child_process';
import { writeFileSync } from 'node:fs';
const names=['baseline','candidate'], order=['baseline','candidate','candidate','baseline','baseline','candidate','candidate','baseline'];
const result={};
for(const mib of [32,128]) for(const scene of ['strings','churn']) {
  const key=scene+'-'+mib, rows=result[key]={baseline:[],candidate:[]};
  for(const v of order) {
    const f='tests/out/compile-bench/frames-'+v+'.wasm';
    const text=execFileSync(process.execPath,['--min-semi-space-size='+mib,'--max-semi-space-size='+mib,'--trace-gc-nvp','host/run.mjs',f,'--',scene],{encoding:'utf8',timeout:120000,maxBuffer:1<<26});
    const a=text.split('\n').find(s=>s.startsWith('frames '+scene+' '))?.split(' ').at(-1).split(',').map(Number);
    const check=text.split('\n').find(s=>s.startsWith('check '+scene+' '))?.trim();
    if(a?.length!==6000||!a.every(Number.isFinite)||!check) throw Error('bad probe output: '+key);
    const worst=a.map((t,i)=>[i,t]).sort((x,y)=>y[1]-x[1]);
    const gc=[...text.matchAll(/\b(\d+(?:\.\d+)?) ms: pause=([\d.]+).*?\bgc=(\S+)/g)].map(m=>[+m[1],+m[2],m[3]]);
    rows[v].push({check,p50:worst[3000][1],p99:worst[59][1],p999:worst[5][1],worst:worst.slice(0,8),gc});
  }
  if(new Set([...rows.baseline,...rows.candidate].map(r=>r.check)).size!==1) throw Error('checksum mismatch '+key);
  console.log(key,JSON.stringify(rows));
}
writeFileSync(process.argv[2],JSON.stringify(result,null,2));