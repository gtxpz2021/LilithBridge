// Node 18+, no packages. Independent reference for all length-four traces.
// Each letter is an event, not a script for choosing the other side's move.
const fs=require('node:fs'),vm=require('node:vm'),path=require('node:path'),assert=require('node:assert/strict');
const source=name=>fs.readFileSync(path.join(__dirname,name),'utf8');
const make=vm.runInThisContext(source('../src/LilithBridge/Interaction.js')+'\ninteraction');
const exercise=vm.runInThisContext(source('InteractionCases.js')+'\nexercise');
console.log('PASS',exercise(make));
let count=0;
function check(trace){
 const w=make({n:0},(s,d)=>d===null?null:{n:s.n+d},s=>({lit:s.n>0}),s=>s);
 let n=0,revision=0,waiting=false,last,reference;
 const anchor=()=>({at:revision,before:n-1,after:n,trail:[]});
 for(const event of trace){
  switch(event){
   case 'o':{
    const ticket=w.offer('a');
    assert.equal(!!ticket,!waiting);
    if(ticket){last=ticket;assert.equal(ticket.view.lit,n>0);waiting=true}
    break;
   }
   case 'a':
    assert.equal(w.answer(last,1).status,waiting?'applied':'stale');
    if(waiting){n++;revision++;waiting=false;reference=anchor()}
    break;
   case 'p':
    assert.equal(w.answer(last).status,waiting?'passed':'stale');waiting=false;break;
   case 's':w.cancel();waiting=false;break;
   case 'b':assert.equal(w.act('a',null).status,'blocked');break;
   case '?':assert.equal(w.preview('a',1).effect.now.lit,n+1>0);break;
   case '+':n++;revision++;waiting=false;w.act('a',1);reference=anchor();break;
   case '-':n--;revision++;waiting=false;w.act('weather',-1);reference?.trail.push(n);break;
   case '>':n++;revision++;waiting=false;w.act('other',1);reference?.trail.push(n);break;
   case 'r':n=0;revision++;waiting=false;reference=undefined;w.restore({n:0});break;
  }
  assert.equal(w.version,revision);assert.equal(w.waiting,waiting);assert.equal(w.view('a').lit,n>0);
  const r=w.check('a');
  assert.equal(r?.at,reference?.at);
  if(!r)continue;
  for(const [part,f] of [[r.facts,v=>v],[r.effect,v=>v>0]]){
   const changed=f(reference.before)!==f(reference.after),later=f(n)!==f(reference.after);
   const back=!later&&reference.trail.some(v=>f(v)!==f(reference.after));
   assert.equal(part.changed.length,+changed);assert.equal(part.still.length,+(changed&&!later));
   assert.equal(part.later.length,+later);assert.equal(part.back.length,+back);
  }
 }
 count++;
}
function enumerate(trace){
 if(trace.length===4){try{check(trace)}catch(e){console.error(trace);throw e}return}
 for(const c of 'oapsb?+->r')enumerate(trace+c);
}
enumerate('');
console.log('PASS',count,'traces of four events');
