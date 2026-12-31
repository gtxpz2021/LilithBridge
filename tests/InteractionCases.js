// Also executed by Test-SunTrial in the actual program worker with #world.
// Water reaches a hidden threshold after time passes. A floating gauge can
// disappear even while the sluice remains open. The rules live here.
function exercise(make){
 const eq=(x,y)=>{if(JSON.stringify(x)!==JSON.stringify(y))throw Error(JSON.stringify([x,y]))};
 const seed={open:false,depth:0};
 const step=(s,a,who)=>{
  if(a==='flow'&&who==='time')s.depth+=Number(s.open);
  else if(a==='open'&&who==='guest')s.open=true;
  else if(a==='drain'&&who==='host')s.depth=0;
  else if(a==='close')s.open=false;
  else {s.depth=999;return null}
  return s;
 };
 const see=(s,who)=>who==='host'?{level:s.depth}:{flag:s.depth>=2};
 const w=make(seed,step,see,s=>s);
 const first=w.offer('guest');
 eq(first.view,{flag:false});eq(w.offer('host'),undefined);
 const tryIt=w.preview('guest','open');
 eq(tryIt.status,'preview');eq(tryIt.facts.changed,['open']);eq(tryIt.effect.changed,[]);
 eq(w.version,0);eq(w.check('guest'),undefined);eq(w.waiting,true);
 eq(w.act('host','open').status,'blocked');eq(w.view('host'),{level:0});
 eq(w.answer(first,'open').status,'applied');eq(w.answer(first,'close').status,'stale');
 eq(w.version,1);
 const old=w.offer('host');
 w.act('time','flow');w.act('time','flow');
 eq(w.answer(old,'drain').status,'stale');eq(w.view('host'),{level:2});
 eq(w.view('guest'),{flag:true});
 const late=w.check('guest');
 eq(late.effect.changed,[]);eq(late.effect.later,['flag']);eq(late.facts.still,['open']);
 late.effect.after.flag=true;
 eq(w.check('guest').effect.after.flag,false);
 eq(w.answer(w.offer('host'),'drain').status,'applied');
 eq(w.check('guest').effect.later,[]);
 eq(w.check('guest').effect.back,['flag']);
 eq(w.check('guest').facts.back,['depth']);
 eq(w.check('guest').facts.still,['open']);
 eq(w.check('host').effect.changed,['level']);
 const before=w.version;
 w.answer(w.offer('guest'));eq(w.version,before);eq(w.check('guest').at,1);
 const taken=w.offer('host');w.cancel();eq(w.answer(taken,'close').status,'stale');
 const rejected=w.answer(w.offer('guest'),'drain');eq(rejected.status,'blocked');eq(w.version,before);
 const dated=w.offer('host');w.restore(seed);eq(w.check('guest'),undefined);
 eq(w.answer(dated,'drain').status,'stale');eq(w.view('host'),{level:0});
 // Added and removed keys, delayed reversal, and a genuine zero.
 const x=make({},(s,a)=>a);
 x.act('a',{n:0});x.act('b',{});eq(x.check('a').facts.later,['n']);
 eq(x.check('a').facts.still,[]);
 x.act('b',{n:0});eq(x.check('a').facts.back,['n']);
 // A simulation, even one that would reverse the state, leaves no trace.
 x.preview('a',{});eq(x.check('b').effect.back,[]);
 eq(x.check('b').effect.later,[]);
 return 'preview / unseen / later / reversed / stale / pass / restore';
}
