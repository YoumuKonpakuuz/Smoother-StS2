// Node 18+. No external packages, real assets or game installation required.
const {test} = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const cp = require('node:child_process');
const kit = path.join(__dirname,'../docs/author-kit');
const cli = path.join(kit,'check-smoother.cjs');
const sheet = require(cli);

function pack(version, width=128) {
  const texture=Buffer.alloc(16);
  texture.write('GST2');texture.writeUInt32LE(1,4);
  texture.writeUInt32LE(width,8);texture.writeUInt32LE(128,12);
  const metadata=Buffer.from('[remap]\ntype="CompressedTexture2D"\npath="res://.godot/imported/card.ctex"\n');
  const bytes=Buffer.alloc(512+metadata.length+texture.length);
  bytes.write('GDPC');bytes.writeUInt32LE(version,4);bytes.writeUInt32LE(2,20);
  bytes.writeBigUInt64LE(512n,24);
  let i=version===3?104:96;
  if(version===3) bytes.writeBigUInt64LE(BigInt(i),32);
  bytes.writeUInt32LE(2,i);i+=4;
  let offset=0;
  for(const [name,data] of [['res://mod/icons/card.png.import',metadata],['.godot/imported/card.ctex',texture]]){
    const key=Buffer.from(name);
    bytes.writeUInt32LE(key.length,i);i+=4;key.copy(bytes,i);i+=key.length;
    bytes.writeBigUInt64LE(BigInt(offset),i);bytes.writeBigUInt64LE(BigInt(data.length),i+8);
    i+=36;data.copy(bytes,512+offset);offset+=data.length;
  }
  return bytes;
}

test('standalone page uses the same local-only inspector as CLI',()=>{
  const html=fs.readFileSync(path.join(kit,'Smoother.html'),'utf8').replace(/\r\n/g,'\n');
  const source=fs.readFileSync(cli,'utf8').replace(/\r\n/g,'\n').split('// Usage:')[0].trim();
  assert.ok(html.includes(source));
  assert.ok(html.includes("default-src 'none'"));
  assert.doesNotMatch(html,/<script\s+src|fetch\s*\(|XMLHttpRequest|\.innerHTML\s*=/i);
});
test('read only supported imported textures',async()=>{
  for (const v of [2,3]) {
    const result=await sheet.catalog(new Blob([pack(v)]));
    assert.deepEqual(result.paths,[{path:'res://mod/icons/card.png',w:128,h:128,kiB:96}]);
    assert.equal((await sheet.catalog(new Blob([pack(v,3000)]))).paths.length,0);
  }
  await assert.rejects(sheet.catalog(new Blob([pack(4)])));
  await assert.rejects(sheet.catalog(new Blob([pack(3).subarray(0,110)])));
});
test('identities, limits and optional target',async()=>{
  const {paths}=await sheet.catalog(new Blob([pack(3)]));
  const valid=sheet.check('\uFEFF# icons\n@FOOL\r\nicons\\card.png','mod',paths);
  assert.equal(valid.hero,'FOOL');
  assert.equal(valid.errors.length,0);
  assert.equal(sheet.output(valid.hero,valid.paths),'@FOOL\nres://mod/icons/card.png\n');
  for(const invalid of ['@*\nicons/card.png','@x\n@y\nicons/card.png','../icons/card.png','file://icons/card.png',
    'res://other/icons/card.png','user://secrets.txt','img/a.tres','file.gd','#'.repeat(4097)+'\nicons/card.png']){
    assert.ok(sheet.check(invalid,'mod',paths).errors.length);
  }
  assert.equal(sheet.check('icons/card.png\nres://mod/icons/card.png','mod',paths).warnings.length,1);
  assert.throws(()=>sheet.check('a.png','../mod',paths));
});
test('exclusive create, no partial invalid file and no edit to manifest/pack',()=>{
  const dir=fs.mkdtempSync(path.join(os.tmpdir(),'smoother-kit-'));
  const main=path.join(dir,'mod.json'), pck=path.join(dir,'mod.pck'), txt=path.join(dir,'smoother.txt');
  const json='{"id":"mod","has_pck":true,"has_dll":false}';
  const run=(...args)=>cp.spawnSync(process.execPath,[cli,main,...args],{encoding:'utf-8'});
  try {
    fs.writeFileSync(main,json);fs.writeFileSync(pck,pack(3));
    assert.equal(run('--list','card').status,0);
    assert.equal(run('--create','icons/card.png').status,1);
    assert.equal(run('--create','@FOOL','../bad.png').status,1);
    assert.equal(fs.existsSync(txt),false);
    assert.equal(run('--create','@FOOL','icons/card.png').status,0);
    assert.equal(run('--create','@OTHER','icons/card.png').status,2);
    assert.equal(run('--check').status,0);
    assert.equal(fs.readFileSync(txt,'utf8'),'@FOOL\nres://mod/icons/card.png\n');
    assert.equal(fs.readFileSync(main,'utf8'),json);
    assert.deepEqual(fs.readFileSync(pck),pack(3));
  } finally {
    for(const name of [main,pck,txt]) if(fs.existsSync(name)) fs.unlinkSync(name);
    fs.rmdirSync(dir);
  }
});

const packLine='[INFO] Loading Godot PCK C:\\Docs\\someone\\mod\\mod.pck';
const room='[INFO] Creating NCombatRoom with mode=ActiveCombat encounter=MOB_A.';
const play='[INFO] Player 1 playing card DUMMY (no target)';
const win='[INFO] CHARACTER.EXAMPLE has won against encounter ENCOUNTER.MOB_A. That\'s 1 win';
const item={path:'res://mod/icons/card.png',kiB:96};
const loadLine='Loading resource: '+item.path;
function inspect(...lines){return sheet.suggest(lines.join('\r\n'),'mod',[item]);}
test('observations are restricted to this catalog, completed encounters and original line numbers',()=>{
  const log=inspect('\uFEFF'+packLine,room,play,loadLine,'Loading resource: res://external/b.png',loadLine,win,room,play,loadLine,win);
  assert.deepEqual(log,{reason:'ok',rooms:2,plays:2,reads:4,observedHero:'EXAMPLE',matches:[{path:item.path,kiB:96,battles:2,loads:3,firstLine:4}]});
  assert.equal(inspect(packLine,loadLine,room,play,loadLine,win).reason,'no-matches');
  assert.equal(inspect(packLine,room,loadLine,play,loadLine,win).reason,'no-matches');
  assert.equal(inspect(packLine,room,play,win,loadLine).reason,'no-matches');
  assert.equal(inspect(packLine,room,play,'[INFO] Wrote 4 bytes to path=user://default/save',loadLine,win).reason,'no-matches');
  assert.equal(inspect(packLine,room,play,'[INFO] Player 1 obtained card',loadLine,win).reason,'no-matches');
  assert.equal(inspect(packLine,room,play,...Array(64).fill(''),loadLine,win).reason,'no-matches');
  assert.equal(inspect(packLine,room,play,...Array(63).fill(''),loadLine,win).reason,'ok');
});
test('missing evidence, alternate path, unrelated encounter and truncated log are distinct from a valid observation',()=>{
  assert.equal(inspect(packLine,room,play,loadLine,room,play,loadLine,win).reason,'no-matches');
  assert.equal(inspect(packLine,room,play,loadLine,play.replace('1','2'),win).reason,'no-closed-combat');
  assert.equal(inspect(packLine,room,play,loadLine,win,room,play,loadLine,win.replace('EXAMPLE','ALT')).observedHero,'');
  assert.equal(inspect(packLine,room,play,win).reason,'no-resource-log');
  for(const head of [[],[packLine,packLine],[packLine+'x'],[packLine.replace('mod.pck','othermod.pck')]])
    assert.equal(inspect(...head,room,play,loadLine,win).reason,'pack-marker');
  for(const end of [[],[win.replace('MOB_A','MOB_B')],['[INFO] Preloading x',win],[room,win]])
    assert.equal(inspect(packLine,room,play,loadLine,...end).reason,'no-closed-combat');
  for(const bad of ['../bad.png','/abs.png','fake.png','C:/log.txt','card.png ', 'card.png#old','card.png\u0000'])
    assert.equal(inspect(packLine,room,play,loadLine.replace('card.png',bad),win).reason,'no-matches');
  assert.throws(()=>sheet.suggest('', '../mod', []));
  assert.throws(()=>sheet.suggest(' '.repeat(sheet.logLimit+1),'mod',[]));
});
test('suggestion CLI is bounded and read-only, with no log excerpts or creation as a side effect',()=>{
  const dir=fs.mkdtempSync(path.join(os.tmpdir(),'smoother-evidence-'));
  const main=path.join(dir,'mod.json'),pck=path.join(dir,'mod.pck'),txt=path.join(dir,'smoother.txt'),log=path.join(dir,'g.log');
  const run=(...args)=>cp.spawnSync(process.execPath,[cli,main,'--suggest',...args],{encoding:'utf8'});
  try {
    fs.writeFileSync(main,'{"id":"mod","has_pck":true,"has_dll":false}');
    fs.writeFileSync(pck,pack(3));fs.writeFileSync(log,[packLine,room,play,loadLine,win].join('\n'));
    const r=run(log);assert.equal(r.status,0);assert.equal(JSON.parse(r.stdout).found,1);
    assert.doesNotMatch(r.stdout,/someone|DUMMY|MOB_A|Docs|win/);
    assert.equal(fs.existsSync(txt),false);
    fs.writeFileSync(txt,'leave as is');
    assert.equal(run(log,'--create').status,2);assert.equal(run(pck).status,2);assert.equal(run().status,2);
    fs.writeFileSync(log,[packLine,room,play,win].join('\n'));assert.equal(run(log).status,1);
    fs.writeFileSync(log,Buffer.from([0xff]));assert.equal(run(log).status,2);
    fs.truncateSync(log,sheet.logLimit+1);assert.equal(run(log).status,2);
    assert.equal(fs.readFileSync(txt,'utf8'),'leave as is');
  } finally {
    for(const f of [main,pck,txt,log])if(fs.existsSync(f))fs.unlinkSync(f);
    fs.rmdirSync(dir);
  }
});

function bundleFixture(patch={}){
  const page=Buffer.alloc(16);page.write('GST2');page.writeUInt32LE(1,4);page.writeInt32LE(1700,8);page.writeInt32LE(600,12);
  const entries={
    'mod/fx/data.tres':'[gd_resource type="SpineSkeletonDataResource" load_steps=3 format=3]\n[ext_resource type="SpineAtlasResource" path="res://mod/fx/example.atlas"]\n[ext_resource type="SpineSkeletonFileResource" path="res://mod/fx/example.skel"]\n',
    'mod/fx/example.atlas.import':'[remap]\ntype="SpineAtlasResource"\npath="res://.godot/imported/test.spatlas"',
    'mod/fx/example.skel.import':'[remap]\ntype="SpineSkeletonFileResource"\npath="res://.godot/imported/test.spskel"',
    '.godot/imported/test.spatlas':JSON.stringify({source_path:'res://mod/fx/example.atlas',atlas_data:'\nimage.png\nsize: 1700,600\n'}),
    '.godot/imported/test.spskel':'metadata placeholder',
    'mod/fx/image.png.import':'[remap]\ntype="CompressedTexture2D"\npath="res://.godot/imported/example.ctex"\n[deps]\n',
    '.godot/imported/example.ctex':page,
    'mod/fx/part.tscn':'[gd_scene load_steps=2 format=3]\n[ext_resource type="Texture2D" path="res://mod/fx/image.png"]\n[node name="X" type="Sprite2D"]',
    ...patch
  };
  const items=Object.entries(entries).filter(e=>e[1]!==null).map(([n,s])=>[Buffer.from(n+'\0'),Buffer.from(s)]);
  const base=8192,b=Buffer.alloc(base+items.reduce((a,x)=>a+x[1].length,0));
  b.write('GDPC');b.writeUInt32LE(3,4);b.writeUInt32LE(2,20);b.writeBigUInt64LE(BigInt(base),24);b.writeBigUInt64LE(104n,32);
  b.writeUInt32LE(items.length,104);let i=108,at=0;
  for(const [name,body]of items){
    b.writeUInt32LE(name.length,i);i+=4;name.copy(b,i);i+=name.length;
    b.writeBigUInt64LE(BigInt(at),i);b.writeBigUInt64LE(BigInt(body.length),i+8);
    i+=36;body.copy(b,base+at);at+=body.length;
  }
  assert.ok(i<=base);return b;
}
const refLoad='Loading resource: res://mod/fx/data.tres';
const imgLoad='Loading resource: res://mod/fx/image.png';
const sceneLoad='Loading resource: res://mod/fx/part.tscn';
const lineLog=(...ls)=>[packLine,room,play,...ls,win].join('\n');
async function parents(patch,...lines){
  return sheet.parents(new Blob([bundleFixture(patch)]),lineLog(...lines),'mod');
}
test('parent review follows actual atlas imports. Large pages remain outside ordinary hints',async()=>{
  const p=await parents({},refLoad,imgLoad);
  assert.equal(p.candidates.length,1);assert.equal(p.candidates[0].imageKiB,5977);
  assert.equal(p.candidates[0].kind,'Spine data');assert.equal(p.candidates[0].observed,1);
  assert.deepEqual(p.candidates[0].images,['res://mod/fx/image.png']);
  assert.equal(p.manual,false);
  const scene=await parents({'mod/smoother.json':'{}'},sceneLoad,imgLoad);
  assert.equal(scene.manual,true);assert.equal(scene.candidates[0].kind,'Scene');
  assert.equal((await sheet.catalog(new Blob([bundleFixture()]))).paths.length,0);
  assert.ok(sheet.check('fx/data.tres','mod',[{path:'res://mod/fx/data.tres',kiB:1}]).errors.length);
});
test('skip script references, missing imports, bad remaps, unknown sizes, early or unobserved dependencies',async()=>{
  for(const patch of [
    {'.godot/imported/test.spskel':null},
    {'.godot/imported/test.spatlas':'{}'},
    {'.godot/imported/test.spatlas':JSON.stringify({source_path:'res://mod/fx/example.atlas',atlas_data:'../outside.png'})},
    {'mod/fx/example.atlas.import':'type="SpineAtlasResource"\npath="res://other/test.spatlas"'},
    {'mod/fx/data.tres':'[gd_resource type="SpineSkeletonDataResource" format=3]\nscript = preload("res://mod/fx.gd")'},
    {'mod/fx/data.tres':'a'.repeat(65537)},
    {'.godot/imported/example.ctex':Buffer.alloc(16)}]){
    assert.equal((await parents(patch,refLoad,imgLoad)).candidates.length,0);
  }
  const unsafeScene='[gd_scene format=3]\n[ext_resource type="Texture2D" path="res://mod/fx/image.png"]\nscript = SubResource("x")';
  assert.equal((await parents({'mod/fx/part.tscn':unsafeScene},sceneLoad,imgLoad)).candidates.length,0);
  for(const lines of [[imgLoad,refLoad],[refLoad],[refLoad,...Array(65).fill(''),imgLoad]])
    assert.equal((await parents({},...lines)).candidates.length,0);
});
test('optional parent inspection is a read-only command, independent of the one-file format',()=>{
  const dir=fs.mkdtempSync(path.join(os.tmpdir(),'smoother-parent-'));
  const main=path.join(dir,'mod.json'),pck=path.join(dir,'mod.pck'),log=path.join(dir,'g.log');
  const query=(...args)=>cp.spawnSync(process.execPath,[cli,main,'--parents',...args],{encoding:'utf8'});
  try {
    fs.writeFileSync(main,'{"id":"mod","has_pck":true,"has_dll":true}');fs.writeFileSync(pck,bundleFixture());
    fs.writeFileSync(log,lineLog(refLoad,imgLoad));
    const r=query(log);assert.equal(r.status,0);assert.equal(JSON.parse(r.stdout).candidates.length,1);
    assert.equal(query(log,'--create').status,2);
    assert.deepEqual(fs.readdirSync(dir).sort(),['g.log','mod.json','mod.pck']);
  }finally{
    for(const f of [main,pck,log])if(fs.existsSync(f))fs.unlinkSync(f);
    fs.rmdirSync(dir);
  }
});

const report=(...entries)=>JSON.stringify({schema:'Smoother.FirstUse.v1',hero:'EXAMPLE',battles:2,entries});
function measured(path,end=1,battles=1,owner='mod'){return {path,owner,end,battles};}
test('compact report uses only validated entries in the current pack, never script paths or stdout text',()=>{
  const main=report(measured(item.path,1,2),measured('res://foreign/path.png',1,1,'foreign'));
  const r=sheet.suggest(main,'mod',[item]);
  assert.equal(r.source,'first-use');
  assert.equal(r.reads,2);
  assert.equal(r.observedHero,'EXAMPLE');
  assert.deepEqual(r.matches,[{path:item.path,kiB:item.kiB,battles:2,atEnd:1}]);
  assert.equal(sheet.suggest(main,'another',[item]).matches.length,0);
  for(const bad of ['res://mod/../a.png','D:/bad.png','res://mod/script.gd','res://mod/a\0b.png','res://mod/.//b.png','file://mod/t.png'])
    assert.throws(()=>sheet.suggest(report(measured(bad)),'mod',[item]));
  for(const invalid of [report(measured(item.path,-1)),report(measured(item.path,1,4)),report(measured(item.path),measured(item.path)),
    report(measured(item.path,'5')),report(measured(item.path,2,1)),report(measured(item.path,1,1,'badOwner')),main.replace('EXAMPLE','*'),main.replace('v1','v2'),report(...Array(65).fill(measured(item.path))),
    main.padEnd(65537,' '),'{','{}'])
    assert.throws(()=>sheet.suggest(invalid,'mod',[item]));
  assert.equal(sheet.suggest(report(),'mod',[item]).reason,'no-matches');
});
test('compact parent evidence separates measured loads from static atlas edges and avoids cross-action attribution',async()=>{
  const root='res://mod/fx/data.tres',page='res://mod/fx/image.png';
  const f=new Blob([bundleFixture()]);
  const r=await sheet.parents(f,report(measured(root,0,2)),'mod');
  assert.equal(r.candidates.length,1);assert.equal(r.candidates[0].observed,0);
  assert.equal(r.candidates[0].atEnd,0);assert.equal(r.candidates[0].firstLine,undefined);
  assert.deepEqual(r.candidates[0].chain,[[root,'res://mod/fx/example.atlas',page]]);
  assert.equal(sheet.suggest(report(measured(root)),'mod',[{path:page,kiB:90}]).matches.length,0);
  assert.equal((await parents({},refLoad,play,imgLoad)).candidates.length,0);
  assert.equal((await parents({},refLoad,win,room,play,imgLoad)).candidates.length,0);
  assert.equal((await parents({},refLoad,imgLoad)).candidates[0].observed,1);
});
test('walk a small same-owner dependency graph once, skip cycles, deep nesting and script references',async()=>{
  const name=i=>'res://mod/fx/scene'+i+'.tscn';
  const child=(p,t='PackedScene')=>'[gd_scene format=3]\n[ext_resource type="'+t+'" path="'+p+'" id="1"]\n';
  const base={'mod/fx/scene1.tscn':child(name(2)),'mod/fx/scene2.tscn':child('res://mod/fx/data.tres','SpineSkeletonDataResource')};
  const inspect=patch=>sheet.parents(new Blob([bundleFixture({...base,...patch})]),report(measured(name(1))),'mod');
  const pass=await inspect({});
  assert.equal(pass.candidates.length,1);
  assert.deepEqual(pass.candidates[0].images,['res://mod/fx/image.png']);
  assert.equal(pass.candidates[0].chain.length,3);
  for(const patch of [
    {'mod/fx/scene2.tscn':child(name(1))},
    {'mod/fx/scene2.tscn':child('res://other/fx/data.tres','SpineSkeletonDataResource')},
    {'mod/fx/scene1.tscn':child(name(2))+'script = ExtResource("X")'},
    {'mod/fx/scene2.tscn':child(name(3)),'mod/fx/scene3.tscn':base['mod/fx/scene2.tscn']},
    {'mod/fx/scene1.tscn':child(name(1))},
    {'mod/fx/scene1.tscn':child(name(4))},
    {'mod/fx/scene2.tscn':base['mod/fx/scene2.tscn'].replace('id="1"','path="res://another/fake.png"')},
  ]) assert.equal((await inspect(patch)).candidates.length,0);
});
test('first use CLI is read-only and rejects forged or oversized entries without touching existing files',()=>{
  const dir=fs.mkdtempSync(path.join(os.tmpdir(),'smoother-first-'));
  const manifest=path.join(dir,'mod.json'),pck=path.join(dir,'mod.pck'),itemPath=path.join(dir,'smoother-first-use-v1.json');
  const run=(...args)=>cp.spawnSync(process.execPath,[cli,manifest,'--parents',...args],{encoding:'utf8'});
  try{
    fs.writeFileSync(manifest,'{"id":"mod","has_pck":true,"has_dll":false}');
    fs.writeFileSync(pck,bundleFixture());
    fs.writeFileSync(itemPath,report(measured('res://mod/fx/data.tres')));
    const r=run(itemPath);assert.equal(r.status,0,r.stderr);
    const result=JSON.parse(r.stdout);assert.equal(result.readOnly,true);assert.equal(result.candidates.length,1);
    assert.equal(result.candidates[0].observed,0);assert.equal(run(manifest).status,2);
    fs.truncateSync(itemPath,sheet.firstUseLimit+1);assert.equal(run(itemPath).status,2);
    assert.deepEqual(fs.readdirSync(dir).sort(),['mod.json','mod.pck','smoother-first-use-v1.json']);
  }finally{
    for(const f of [manifest,pck,itemPath])if(fs.existsSync(f))fs.unlinkSync(f);
    fs.rmdirSync(dir);
  }
});

test('an alternate resource directory must still be present in the selected main pack',()=>{
  const path='res://test_hero/ink/test.png',p={path,kiB:96};
  const data=report(measured(path,2,2,'TestHero'));
  assert.equal(sheet.suggest(data,'TestHero',[p]).matches.length,1);
  assert.equal(sheet.suggest(data,'Other',[p]).matches.length,0);
  assert.equal(sheet.suggest(data,'TestHero',[]).matches.length,0);
  assert.throws(()=>sheet.suggest(report(measured(path,1,1,'AnUnrelatedHero')),'TestHero',[p]));
});

test('distinguish observed roots, reported child paths and ambiguous reverse scene links',async()=>{
  const root='res://mod/fx/data.tres', page='res://mod/fx/image.png',other='res://mod/fx/two.png';
  const scene='[gd_scene load_steps=3 format=3]\n[ext_resource type="Texture2D" path="'+page+'"]\n[ext_resource type="Texture2D" path="'+other+'"]\n';
  const extra={
    'mod/fx/two.png.import':'[remap]\ntype="CompressedTexture2D"\npath="res://.godot/imported/example.ctex"\n[deps]\n',
    'mod/fx/player.tscn':scene,'mod/fx/enemy.tscn':scene,
    'mod/fx/unsafe.tscn':scene+'[ext_resource type="Script" path="res://mod/fx/code.gd"]',
    'mod/fx/duplicate.tscn':scene.replace(other,page)
  };
  const f=new Blob([bundleFixture(extra)]);
  const scan=(...paths)=>sheet.parents(f,report(...paths.map(p=>measured(p))),'mod');
  const t=await scan(root,page,other);
  assert.deepEqual(t.candidates[0].alsoInReport,[page]);
  assert.equal(t.candidates.length,1);
  assert.deepEqual(t.possibleScenes.map(x=>x.path),['res://mod/fx/player.tscn','res://mod/fx/enemy.tscn']);
  assert.ok(t.possibleScenes.every(x=>x.inferred && x.battles===undefined && x.atEnd===undefined &&
    x.firstLine===undefined && x.alsoInReport.length===2));
  const onlyPics=await scan(page,other);
  assert.equal(onlyPics.reason,'ok');assert.equal(onlyPics.candidates.length,0);
  assert.equal(onlyPics.possibleScenes.length,2);
  assert.equal((await scan(page)).possibleScenes.length,0);
  const one=await scan(page,other,'res://mod/fx/player.tscn');
  assert.equal(one.candidates.length,1);assert.equal(one.possibleScenes.length,1);
  assert.equal(one.possibleScenes[0].path,'res://mod/fx/enemy.tscn');
  assert.equal((await scan(root)).candidates[0].alsoInReport.length,0);
});
