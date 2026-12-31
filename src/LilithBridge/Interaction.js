// This function also travels as source in a saved program. No DOM, I/O, actor
// names, grid, clock or random choice. The caller supplies a pure synchronous
// reducer and projections to flat records of primitives (or typed arrays).
function interaction(initial,step,see=s=>s,facts=see){
 const copy=x=>structuredClone(x),history=new Map();
 let state=copy(initial),version=0,pending;
 const view=who=>copy(see(copy(state),who));
 function sample(s,who){
  return copy([facts(copy(s),who),see(copy(s),who)]);
 }
 function diff(a,b){
  const keys=Object.keys(b).filter(k=>!Object.is(a[k],b[k])||!Object.hasOwn(a,k));
  for(const k of Object.keys(a))if(!Object.hasOwn(b,k))keys.push(k);
  return keys;
 }
 function shift(a,b,c,path){
  const changed=diff(a,b),later=diff(b,c),set=new Set(later);
  const back=[...path].filter(k=>!set.has(k));
  return {changed,still:changed.filter(k=>!set.has(k)),later,back,after:b,now:c};
 }
 function report(entry,now){
  if(!entry)return;
  const [at,a,b,path]=entry;
  const read=i=>shift(a[i],b[i],now[i],path[i]);
  return {at,facts:read(0),effect:read(1)};
 }
 function run(who,input,preview){
  const next=step(copy(state),copy(input),who);
  if(next==null)return {status:'blocked'};
  const after=sample(next,who),entry=[version+1,sample(state,who),after,[new Set(),new Set()]];
  const out=report(entry,after);
  if(preview)return {status:'preview',...out};
  // Remember which projected fields left their baseline and returned.
  // All projections finish before mutation. No action text or event log.
  const updates=[];
  for(const [actor,r] of history)if(actor!==who)
   sample(next,actor).forEach((v,i)=>updates.push([r[3][i],diff(r[2][i],v)]));
  state=copy(next);version++;pending=null;history.set(who,entry);
  for(const [set,keys] of updates)for(const k of keys)set.add(k);
  return {status:'applied',...copy(out)};
 }
 return {
  get version(){return version},
  get waiting(){return !!pending},
  view,check:who=>history.has(who)?report(copy(history.get(who)),sample(state,who)):undefined,
  preview:(who,input)=>run(who,input,true),
  act:(who,input)=>run(who,input,false),
  offer(who){
   if(!pending)return pending=Object.freeze({who,version,view:view(who)});
  },
  answer(ticket,input){
   if(!pending||pending!==ticket)return {status:'stale'};
   pending=null;
   return input===undefined?{status:'passed'}:run(ticket.who,input,false);
  },
  cancel(){pending=null},
  restore(next){state=copy(next);version++;pending=null;history.clear()}
 };
}
