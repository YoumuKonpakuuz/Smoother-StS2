// Shared by the local author page and Node validator. All reads are bounded.
const Sheet = (() => {
  'use strict';
  const mib = 1024 * 1024;
  const validId = s => typeof s === 'string' && /^(?!\.)(?!.*\.\.)[\p{L}\p{Nd}_.-]{1,96}$/u.test(s);
  const roleId = s => typeof s === 'string' && /^[\p{L}\p{Nd}_.-]{1,96}$/u.test(s);
  const validPath = p => typeof p === 'string' && p.length <= 256 && /^res:\/\/[^./][^/]*\/.+\.(png|jpg|jpeg|webp)$/.test(p) &&
    !/[\\:#?\x00-\x1f\x7f-\x9f]/.test(p.slice(6)) && !p.includes('..') && !p.includes('/./') && !p.slice(6).includes('//');
  function assert(ok, msg) { if (!ok) throw Error(msg); }
  const decode = buffer => new TextDecoder('utf-8', {fatal:true}).decode(buffer);
  const bytes = text => new TextEncoder().encode(text).length;
  const estimate = (w,h) => (w>0 && h>0 && w<=2048 && h<=2048 && w*h*6<=4*mib) ? Math.max(64, Math.ceil(w*h*6/1024)) : 0;
  async function indexPack(file,details=false) {
    async function read(start, length) {
      assert(Number.isSafeInteger(start) && Number.isSafeInteger(length) && start>=0 && length>=0 &&
        length<=4*mib && start+length<=file.size,'PCK bounds');
      const buf=await file.slice(start,start+length).arrayBuffer();
      assert(buf.byteLength===length,'Incomplete file');
      return new DataView(buf);
    }
    const head=await read(0,40);
    const version=head.getUint32(4,true), flags=head.getUint32(20,true);
    assert(head.getUint32(0,true)===0x43504447 && [2,3].includes(version) && !(flags&~2),'Unsupported or encrypted PCK');
    const base=Number(head.getBigUint64(24,true)), offset=version===3 ? Number(head.getBigUint64(32,true)) : 96;
    assert(base<=file.size && offset>=96 && offset+4<=file.size,'Invalid pack header');
    const index=await read(offset,Math.min(file.size-offset,4*mib));
    const total=index.getUint32(0,true);
    assert(total>0 && total<=32768,'Unsupported PCK file count');
    let pos=4;
    const files=new Map(), imports=[];
    for (let i=0;i<total;i++) {
      const length=index.getUint32(pos,true); pos+=4;
      assert(length>0 && length<=1024 && pos+length+36<=index.byteLength,'Invalid or oversized PCK index');
      let name=decode(new Uint8Array(index.buffer,pos,length)).replace(/\0+$/,'');pos+=length;
      if (!name.startsWith('res://')) name='res://'+name;
      const start=base+Number(index.getBigUint64(pos,true)), size=Number(index.getBigUint64(pos+8,true));
      const entryFlags=index.getUint32(pos+32,true);pos+=36;
      const img=name.endsWith('.import') && validPath(name.slice(0,-7));
      const metadata=details && /\.(?:tres|tscn|import|gdshader|spatlas|spskel|json)$/.test(name);
      if (entryFlags || (!img && !name.endsWith('.ctex') && !metadata)) continue;
      assert(start>=base && size>0 && start+size<=file.size && !files.has(name),'Invalid or duplicate entry');
      files.set(name,{start,size});
      if (img && size<=8192) imports.push(name);
    }
    return {read,files,imports};
  }
  async function catalog(file, progress=()=>{}) {
    const {read,files,imports}=await indexPack(file);
    const paths=[], skipped=[];
    let done=0;
    async function inspect(name) {
      const entry=files.get(name), path=name.slice(0,-7);
      const meta=decode((await read(entry.start,entry.size)).buffer);
      if (!meta.includes('type="CompressedTexture2D"')) return;
      let best=0,item;
      for (let line of meta.split(/\r\n?|\n/)) {
        line=line.trim();
        if (line==='[deps]' || line==='[params]') break;
        const m=line.match(/^path(?:\.[^=]+)?="([^"]+\.ctex)"$/);
        if (!m || !files.has(m[1])) continue;
        const texture=files.get(m[1]);
        if (texture.size<16) continue;
        const h=await read(texture.start,16);
        if (h.getUint32(0,true)!==0x32545347 || h.getUint32(4,true)>1) { best=0;break; }
        const w=h.getInt32(8,true), y=h.getInt32(12,true), cost=estimate(w,y);
        if (!cost) { best=0;break; }
        if (cost>best) {best=cost;item={path,w,h:y,kiB:cost};}
      }
      if (best) paths.push(item); else skipped.push(path);
    }
    for (let i=0;i<imports.length;i+=12) {
      await Promise.all(imports.slice(i,i+12).map(inspect));
      done=Math.min(i+12,imports.length);progress(done,imports.length);
    }
    paths.sort((a,b)=>a.kiB-b.kiB || (a.path<b.path?-1:1));
    return {paths,skipped,imports:imports.length};
  }
  function check(text,id,items) {
    assert(validId(id),'Invalid manifest id');
    const available=new Map(items.map(i=>[i.path,i])), paths=[], errors=[], warnings=[];
    if (bytes(text)>4096) errors.push('4 KiB limit');
    let hero='', started=false, size=0;
    text.replace(/^\uFEFF/,'').split(/\r\n?|\n/).forEach((raw,n)=>{
      const line=raw.trim(), at='L'+(n+1)+' ';
      if (!line || line.startsWith('#')) return;
      if (line.startsWith('@')) {
        if (started || !roleId(line.slice(1))) errors.push(at+'invalid @ROLE');
        else hero=line.slice(1);
        started=true; return;
      }
      started=true;
      const path=line.replace(/\\/g,'/'), full=path.startsWith('res://') ? path : 'res://'+id+'/'+path;
      if (!validPath(full) || !available.has(full)) { errors.push(at+'unknown, unsafe or oversized texture');return; }
      if (paths.includes(full)) {warnings.push(at+'duplicate');return;}
      paths.push(full);size+=available.get(full).kiB;
    });
    if (!paths.length) errors.push('No eligible images');
    if (paths.length>8) errors.push('8 image limit');
    if (size>8192) errors.push('8 MiB limit');
    return {hero, paths,kiB:size, errors,warnings};
  }
  function output(hero, paths) {return (hero?'@'+hero+'\n':'')+paths.join('\n')+(paths.length?'\n':'');}
  // Offline hints. An engine "Loading resource" line is a load attempt,
  // not proof of a cache miss, a successful draw, ownership or time saved.
  const logLimit = 32*mib;
  // Evidence is local, advisory and independent from the game/asset manifest.
  // A direct C# request does not prove a texture dependency itself was slow.
  const firstUseLimit = 64 * 1024;
  function fromReport(text,id,items,allowed) {
    assert(bytes(text)<=firstUseLimit,'Expected a first-use report up to 64 KiB');
    let x;
    try { x=JSON.parse(text.replace(/^\uFEFF/,'')); }
    catch { throw Error('Invalid first-use report'); }
    assert(x && x.schema==='Smoother.FirstUse.v1' && roleId(x.hero) &&
      Number.isInteger(x.battles) && x.battles>0 && x.battles<=2 &&
      Array.isArray(x.entries) && x.entries.length<=32,'Invalid first-use report');
    const catalog=new Map(items.map(s=>[s.path,s])),used=new Set(),matches=[];
    const fold=s=>s.replace(/[_-]/g,'').toUpperCase();
    for(const item of x.entries) {
      assert(item && typeof item.path==='string' && validId(item.owner) && !used.has(item.path) &&
        Number.isInteger(item.battles) && item.battles>0 && item.battles<=x.battles &&
        Number.isInteger(item.end) && item.end>=0 && item.end<=item.battles,
        'Invalid first-use entry');
      const p=item.path,m=/^res:\/\/([^/]+)\//.exec(p);
      assert(m && validId(m[1]) && ownFile(p,m[1]) && p.length+item.owner.length<=256 &&
        (item.owner===m[1] || (fold(item.owner) && fold(m[1])===fold(item.owner))) &&
        /\.(png|jpg|jpeg|webp|tscn|tres)$/.test(p),'Invalid first-use path');
      used.add(p);
      if(item.owner!==id || !catalog.has(p) || !allowed(p))continue;
      matches.push({path:p,kiB:catalog.get(p).kiB,battles:item.battles,atEnd:item.end});
    }
    matches.sort((a,b)=>b.battles-a.battles||b.atEnd-a.atEnd||a.path.localeCompare(b.path));
    return {reason:matches.length?'ok':'no-matches',source:'first-use',rooms:x.battles,
      observedHero:matches.length?x.hero:'',reads:x.entries.length,matches};
  }
  function suggest(text,id,items) {return observed(text,id,items,validPath);}
  function observed(text,id,items,allowed,group=false) {
    assert(validId(id) && typeof text==='string' && text.length<=logLimit && bytes(text)<=logLimit,'Expected one UTF-8 game log up to 32 MiB');
    if(/^\s*\{/.test(text))return fromReport(text,id,items,allowed);
    const catalog = new Map(items.map(x=>[x.path,x]));
    const candidates=new Map(), firstSeen=new Map(), heroes=new Set();
    let packages=0, rooms=0, plays=0, reads=0, number=0, gap=0, open=null;
    const mark='[INFO] Loading Godot PCK ', load='Loading resource: res://';
    // Walk one line at a time. Never echo a game log, arbitrary card names or local paths.
    for(let pos=0;pos<text.length;) {
      let end=text.indexOf('\n',pos);
      if(end<0)end=text.length;
      let line=text.slice(pos,end);pos=end+1;++number;
      if(number===1 && line.startsWith('\uFEFF'))line=line.slice(1);
      if(line.endsWith('\r'))line=line.slice(0,-1);
      ++gap;
      if(line.length>4096)continue;
      if(line.startsWith(mark)){
        const file=line.slice(mark.length).replace(/\\/g,'/').split('/').pop();
        if(file===id+'.pck')packages++;
        open=null;continue;
      }
      if(line.startsWith(load))reads++;
      if(packages!==1)continue;
      if(line.startsWith('[INFO] Creating NCombatRoom ')){
        const m=/^\[INFO\] Creating NCombatRoom with mode=ActiveCombat encounter=([^\s]{1,256})\.$/.exec(line);
        open=m?{encounter:m[1],player:'',mixed:false,active:false,loads:new Map()}:null;continue;
      }
      const play=open && /^\[INFO\] Player ([0-9]{1,20}) playing card \S/.exec(line);
      if(play){
        if(open.player && open.player!==play[1])open.mixed=true;
        open.player=play[1];open.active=true;++plays;gap=0;continue;
      }
      if(open && line.startsWith('[INFO] CHARACTER.')){
        const win=/^\[INFO\] CHARACTER\.([^\s]{1,96}) has won against encounter ENCOUNTER\.(\S+)\.(?: |$)/.exec(line);
        if(win){
          if(open.player && !open.mixed && win[2]===open.encounter && roleId(win[1])){
            rooms++;
            for(const [path,v] of open.loads){
              let record=candidates.get(path);
              if(!record && firstSeen.get(path)!==v.first)continue;
              if(heroes.size<2)heroes.add(win[1]);
              if(!record) {
                record={path,kiB:catalog.get(path).kiB,battles:0,loads:0,firstLine:v.first};
                if(group)record.playNumber=v.playNumber;
                candidates.set(path,record);
              }
              record.battles++;record.loads+=v.count;
            }
          }
          open=null;
        }
        continue;
      }
      if(open && /^\[INFO\] (?:Creating |Preloading |Loading save|Returning to |Unloading )/.test(line)){
        open=null;continue;
      }
      if(open && /^\[INFO\] (?:Wrote |Card rarity:|Player [0-9]+ (?:obtained|selected card reward))/.test(line))open.active=false;
      if(!line.startsWith(load))continue;
      const path=line.slice('Loading resource: '.length);
      if(!catalog.has(path)||!allowed(path))continue;
      const match=open && open.active && gap<=64;
      if(!firstSeen.has(path))firstSeen.set(path,number);
      if(!match)continue;
      let v=open.loads.get(path);
      if(!v){v={first:number,count:0,playNumber:plays};open.loads.set(path,v);}
      v.count++;
    }
    const reason=packages!==1?'pack-marker':!reads?'no-resource-log':!rooms?'no-closed-combat':!candidates.size?'no-matches':'ok';
    const matches=reason==='ok'?[...candidates.values()].sort((a,b)=>b.battles-a.battles||b.loads-a.loads||a.firstLine-b.firstLine):[];
    const observedHero=matches.length && heroes.size===1?[...heroes][0]:'';
    return {reason,rooms,plays,reads,observedHero,matches};
  }
  // Optional inspection for authors. Only inspect named, bounded text metadata and
  // image headers. Never instantiate a scene, read shader source or execute scripts.
  const ownFile = (p,id) => p.startsWith('res://'+id+'/') && p.length<=256 &&
    validPath(p+'.png') && !/["<>|]/.test(p);
  async function parents(file,text,id) {
    const {read,files,imports}=await indexPack(file,true);
    const scope=p=>ownFile(p,id)&&/\.(?:tres|tscn)$/.test(p);
    const roots=[...files.keys()].filter(scope).map(path=>({path}));
    const first=observed(text,id,roots,scope,true);
    const {matches,...diagnosis}=first;
    const manual=files.has('res://'+id+'/smoother.json');
    const compact=first.source==='first-use';
    if(!matches.length && !compact)return {...diagnosis,manual,candidates:[],checked:0,ignored:0};
    const pages=imports.map(p=>({path:p.slice(0,-7)})).filter(x=>ownFile(x.path,id));
    const signals=observed(text,id,pages,validPath,true);
    const textures=new Map(signals.matches.map(x=>[x.path,x]));
    let remaining=mib;
    async function inspect(p,cap) {
      const e=files.get(p);
      assert(e && e.size<=cap && e.size<=remaining,'Unsupported metadata');
      remaining-=e.size;
      return decode((await read(e.start,e.size)).buffer);
    }
    async function remap(p,kind,suffix){
      const body=(await inspect(p+'.import',8192)).split(/^\[(?:params|deps)\]/m,1)[0];
      const targets=Array.from(body.matchAll(/^path(?:\.[^=\r\n]+)?="(res:\/\/\.godot\/imported\/[^"\r\n]+)"\s*$/gm),m=>m[1]);
      assert(body.includes('type="'+kind+'"') && targets.length>0 && targets.length<=4 &&
        targets.every(x=>files.has(x)&&x.endsWith(suffix)),'No imported target');
      return targets;
    }
    async function image(p){
      assert(ownFile(p,id) && validPath(p),'Image outside owner');
      const targets=await remap(p,'CompressedTexture2D','.ctex');
      let size=0;
      for(const s of targets){
        const entry=files.get(s);
        assert(entry.size>=16,'Invalid header');
        const h=await read(entry.start,16);
        const w=h.getInt32(8,true),y=h.getInt32(12,true);
        assert(h.getUint32(0,true)===0x32545347 && h.getUint32(4,true)<=1 &&
          w>0 && y>0 && w<=2048 && y<=2048,'Unsupported texture header');
        size=Math.max(size,Math.ceil(w*y*6/1024),64);
      }
      return size;
    }
    async function inspectRoot(r){
      const related=new Set(), visited=new Set(),progress=new Set();
      const chain=[];
      async function walk(p,depth){
        assert(depth<=2 && !progress.has(p),'Cycle or excessive depth');
        if(visited.has(p))return;
        assert(visited.size<8 && scope(p),'Unsupported child');
        visited.add(p); progress.add(p);
        const source=await inspect(p,65536);
        const lines=source.split(/\r?\n/);
        const entries=lines.filter(l=>/^\s*\[ext_resource\b/.test(l)).map(l=>{
          const type=/\btype="([^"]+)"/.exec(l)?.[1],path=/\bpath="([^"]+)"/.exec(l)?.[1];
          assert(type && path && ownFile(path,id) && (l.match(/\bpath\s*=/g)||[]).length===1 &&
            (l.match(/\btype\s*=/g)||[]).length===1,'Unknown dependency');
          return {type,path};
        });
        assert(entries.length>0&&entries.length<=16&&!/(\bscript\s*=|\bscript_class\b|\bGDScript\b|\bCSharpScript\b|\.gd"|\.cs"|\.gdc"|\.dll")/i.test(source),'Review manually');
        if(p.endsWith('.tres')){
          const atlas=entries.find(v=>v.type==='SpineAtlasResource'&&v.path.endsWith('.atlas'));
          const skeleton=entries.find(v=>v.type==='SpineSkeletonFileResource'&&v.path.endsWith('.skel'));
          assert(/^\[gd_resource type="SpineSkeletonDataResource"[\s\]]/.test(source)&&entries.length===2&&atlas&&skeleton,'Not a supported Spine resource');
          const imported=await remap(atlas.path,atlas.type,'.spatlas');
          await remap(skeleton.path,skeleton.type,'.spskel');
          assert(imported.length===1,'Unsupported atlas');
          const metadata=JSON.parse(await inspect(imported[0],65536));
          assert(metadata.source_path===atlas.path&&typeof metadata.atlas_data==='string','Invalid atlas');
          const prefix=atlas.path.slice(0,atlas.path.lastIndexOf('/')+1);
          for(const page of metadata.atlas_data.replace(/\r\n/g,'\n').trim().split(/\n\s*\n/)) {
            const name=page.split('\n',1)[0];
            assert(/^[^\\/:?#\u0000-\u001f]+\.(png|webp|jpg|jpeg)$/.test(name),'Unrecognized atlas page');
            related.add(prefix+name);
            assert(related.size<=8,'Too many pages');
            chain.push([p,atlas.path,prefix+name]);
          }
        } else {
          assert(/^\[gd_scene[\s\]]/.test(source),'Unsupported scene');
          for(const v of entries) {
            if(v.type==='Texture2D'&&validPath(v.path)) {
              related.add(v.path);chain.push([p,v.path]);
            } else if((v.type==='PackedScene'&&v.path.endsWith('.tscn')) ||
                      (v.type==='SpineSkeletonDataResource'&&v.path.endsWith('.tres'))) {
              chain.push([p,v.path]);await walk(v.path,depth+1);
            } else assert(v.type==='Shader'&&v.path.endsWith('.gdshader')&&files.has(v.path),'Unknown scene dependency');
          }
        }
        assert(chain.length<=32 && related.size<=8,'Too many edges');
        progress.delete(p);
      }
      await walk(r.path,0);
      assert(related.size,'Unrecognized image set');
      let imageKiB=0;
      for(const p of related)imageKiB+=await image(p);
      const loads=[...related].filter(p=>{
        const t=textures.get(p);
        return t && t.playNumber===r.playNumber && t.firstLine>r.firstLine && t.firstLine<=r.firstLine+64;
      });
      assert((compact||loads.length)&&imageKiB<=24576,'No correlated root or over budget');
      const kind=r.path.endsWith('.tres')?'Spine data':'Scene';
      const item={kind,path:r.path,images:[...related],observed:loads.length,imageKiB,chain};
      if(compact)item.alsoInReport=item.images.filter(p=>textures.has(p));
      if(r.inferred)return {...item,inferred:true};
      return {...item,battles:r.battles,...(compact?{atEnd:r.atEnd}:{firstLine:r.firstLine})};
    }
    const candidates=[];let checked=0;
    for(const r of matches.slice(0,32)) {
      checked++;
      try { candidates.push(await inspectRoot(r)); } catch { /* unverified format or dependency */ }
    }
    // A packed scene may be gone by the time its textures are sampled.
    // Separate possible containers from observed roots, including cases
    // where several scenes use the same images. Never invent a timestamp.
    const possibleScenes=[];
    let searched=0;
    if(compact&&textures.size>=2) {
      const direct=new Set(matches.map(x=>x.path));
      for(const r of roots) {
        if(checked+searched>=32||remaining<=0||possibleScenes.length>=8)break;
        if(direct.has(r.path)||!r.path.endsWith('.tscn'))continue;
        ++searched;
        try {
          const item=await inspectRoot({...r,inferred:true});
          if(item.alsoInReport.length>=2)possibleScenes.push(item);
        } catch { /* unknown or unsupported scene */ }
      }
    }
    if(possibleScenes.length)diagnosis.observedHero=signals.observedHero;
    return {...diagnosis,reason:candidates.length||possibleScenes.length?'ok':'no-matches',manual,
      candidates,checked,ignored:matches.length-candidates.length,possibleScenes,searched};
  }
  return {validId,roleId,validPath,estimate,bytes,catalog,check,output,suggest,logLimit,firstUseLimit,parents};
})();

// Usage: node check-smoother.cjs <path-to-mod.json> [--list [search] | --suggest <godot.log or smoother-first-use-v1.json> | --parents <same file> | --check | --create [@ROLE] path...]
// Read-only unless --create is explicit. Creation is exclusive. The pack is data, never executed.
if (typeof module !== 'undefined' && module.exports) {
  module.exports = Sheet;
  if (require.main === module) (async () => {
    const fs=require('node:fs'), p=require('node:path');
    const [input,mode='--check',...args]=process.argv.slice(2),query=args[0]||'';
    if (!input || !['--list','--suggest','--parents','--check','--create'].includes(mode) || !input.endsWith('.json') ||
        (mode==='--check'&&args.length) || (mode==='--list'&&args.length>1) || (['--suggest','--parents'].includes(mode)&&(args.length!==1||!(/\.log$/i.test(query)||p.basename(query).toLowerCase()==='smoother-first-use-v1.json'))) || (mode==='--create'&&!args.length))
      throw Error('node check-smoother.cjs <mod.json> [--list [query] | --suggest <godot.log or smoother-first-use-v1.json> | --parents <same file> | --check | --create [@ROLE] path...]');
    const readSmall=(file,size)=>{
      const stat=fs.lstatSync(file);
      if (!stat.isFile() || stat.size>size) throw Error('Expected a small regular file: '+p.basename(file));
      return new TextDecoder('utf-8',{fatal:true}).decode(fs.readFileSync(file));
    };
    const evidence=()=>readSmall(query,/\.log$/i.test(query)?Sheet.logLimit:Sheet.firstUseLimit);
    const manifest=JSON.parse(readSmall(input,256*1024)), id=manifest.id;
    if (!Sheet.validId(id) || manifest.has_pck!==true) throw Error('Requires manifest id and has_pck=true');
    const folder=p.dirname(input),pack=p.join(folder,id+'.pck'),stat=fs.lstatSync(pack);
    if (!stat.isFile()) throw Error('Main PCK must be a regular file');
    const fd=fs.openSync(pack,'r');
    let result;
    try {
      const file={size:stat.size,slice:(start,end)=>({arrayBuffer:async()=>{
        const b=new Uint8Array(end-start);
        if (fs.readSync(fd,b,0,b.length,start)!==b.length) throw Error('Incomplete read');
        return b.buffer;
      }})};
      if(mode==='--parents'){
        const report=await Sheet.parents(file,evidence(),id);
        console.log(JSON.stringify({id,readOnly:true,...report},null,2));
        if(!['ok','no-matches'].includes(report.reason))process.exitCode=1;
        return;
      }
      result=await Sheet.catalog(file);
    } finally { fs.closeSync(fd); }
    if (mode==='--suggest') {
      const {matches,...status}=Sheet.suggest(evidence(),id,result.paths);
      console.log(JSON.stringify({id,...status,found:matches.length,first:matches.slice(0,40)},null,2));
      if(!['ok','no-matches'].includes(status.reason))process.exitCode=1;
      return;
    }
    if (mode==='--list') {
      const items=result.paths.filter(x=>x.path.toLowerCase().includes(query.toLowerCase()));
      console.log(JSON.stringify({id,eligible:result.paths.length,matches:items.length,first:items.slice(0,40)},null,2));
      return;
    }
    const target=p.join(folder,'smoother.txt'), create=mode==='--create';
    if (create && args.some(s=>!s.trim() || /[\r\n\0]/.test(s)||s.trim().startsWith('#')))
      throw Error('Pass one path per argument. No directives or comments.');
    const sheet=create ? args.join('\n')+'\n' : readSmall(target,4096);
    const report=Sheet.check(sheet,id,result.paths);
    if (!report.hero && manifest.has_dll!==true) report.errors.push('A pack without a character DLL needs an @ROLE selector');
    if (report.errors.length || report.warnings.length) process.exitCode=1;
    else if (create) {
      const content=Sheet.output(report.hero,report.paths);
      if(Sheet.bytes(content)>4096)throw Error('Expanded file exceeds 4 KiB');
      fs.writeFileSync(target,content,{encoding:'utf8',flag:'wx'});
      report.created='smoother.txt';
    }
    console.log(JSON.stringify({id,...report},null,2));
  })().catch(e=>{console.error(e.message);process.exitCode=2;});
}
