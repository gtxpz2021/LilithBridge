// One surface, owned by the page. Only an explicit click requests a turn.
// Incoming lines are parsed as data. Never execute a line or infer an edit from speech.
function jointSheet(o){
 const {cells,cols,rows,colors,scale=1,wire,example}=o,stage=window.lilithStage;
 const find=id=>document.getElementById(id),width=cols*scale,board=find('joint');
 const native=typeof stage?.play==='function',shelf=typeof stage?.restoreSheet==='function';
 board.innerHTML='<div class="tools"><button id="pen">自己写一笔</button><button id="again" hidden>借刚才的笔</button><button id="save" hidden>收下这一版</button><button id="book" hidden>翻合玩信笺</button><button id="stop" hidden>不等了</button></div>'+
 '<div id="trace" role="status"></div><div id="edit" hidden><label id="how" for="line"></label><input id="line" maxlength="180" autocomplete="off"><button id="put">落下这一笔</button></div><div id="sheets"></div>';
 const pass=find('pass'),draft=find('line'),trace=find('trace'),sheets=find('sheets');
 let plan='',restored='',borrow='',inFlight=false,waiting=false,savable=false;
 const say=t=>trace.textContent=t;
 const snapshot=()=>({a:cells.slice(),mode:o.mode()});
 let shown=snapshot();
 const world=interaction(shown,(s,op)=>op?.load||(op?.next&&{a:op.next,mode:s.mode}),
  s=>o.look?s.a.map((v,i)=>o.look(v,i,s.mode)):s.a,s=>s.a);
 function sync(){
  if(!o.busy()&&(o.mode()!==shown.mode||cells.some((v,i)=>shown.a[i]!==v))){
   shown=snapshot();
   world.act('local',{load:shown});
  }
 }
 function report(m=world.check('guest')){
  if(restored)return restored+'。与取回时相比有'+restoredCells.reduce((n,v,i)=>n+(v!==cells[i]),0)+'格不同。';
  if(!m)return '';
  const a=m.facts,e=m.effect;
  return '上回接笔改'+a.changed.length+'格，仍同值'+a.still.length+'格。整面较落笔后又有'+a.later.length+'格不同。'+
   '当时'+e.changed.length+'格'+o.sense+'。'+(o.look&&e.changed.length?'其中现在仍同色'+e.still.length+'格。':'')+
   (a.back.length?'期间有'+a.back.length+'格改过又复原。':'');
 }
 let restoredCells;
 trace.onpointerenter=()=>{if(!waiting)trace.title=report()};
 function refresh(){
  pass.hidden=!native;pass.disabled=inFlight||o.busy();
  find('stop').hidden=!waiting;
  for(const id of ['save','book','put','pen','again'])find(id).disabled=waiting||o.busy();
  find('save').hidden=!shelf||!savable;
  find('book').hidden=!shelf;
  find('again').hidden=!borrow;
  sync();
 }
 function parse(text){
  const plan=text.split('|')[0].replaceAll('，',',').replaceAll('；',';').trim();
  const next=cells.slice(),region=new Set();
  if(plan!=='留'){
   if(!plan||text.length>180)return;
   for(const stroke of plan.split(';')){
    const words=stroke.trim().split(/\s+/),v=colors.indexOf(words.shift().toUpperCase());
    if(v<0||!words.length)return;
    let prev;
    for(const p of words){
     if(!/^\d{1,2},\d{1,2}$/.test(p))return;
     const [x,y]=p.split(',').map(Number);
     if(x>=cols||y>=rows)return;
     const [x0,y0]=prev&&wire?prev:[x,y],n=Math.max(1,Math.abs(x-x0),Math.abs(y-y0));
     for(let k=1;k<=n;k++){
      const a=Math.round(x0+(x-x0)*k/n),b=Math.round(y0+(y-y0)*k/n);
      for(let j=0;j<scale;j++)for(let i=0;i<scale;i++){
       const z=(b*scale+j)*width+a*scale+i;
       region.add(z);next[z]=v;
      }
     }
     prev=[x,y];
    }
   }
  }
  return {plan,next,region};
 }
 function receive(text,ticket){
  const parsed=parse(text);
  const r=ticket?world.answer(ticket,parsed||null):world.act('local',parsed);
  if(r.status!=='applied'){
   say(r.status==='stale'?'手上这版变了，回音没有落笔。':'这笔没落下。收到的是「'+text+'」');refresh();return;
  }
  const n=r.facts.changed.length;
  if(ticket){
   plan=parsed.plan==='留'?'':parsed.plan;
   if(plan)borrow=plan;
   restored='';savable=true;
  }
  shown={a:parsed.next,mode:o.mode()};
  if(n)o.commit(parsed.next,parsed.region);
  say((ticket?'接笔':'本机')+'「'+text+'」　'+n+' 格改写，'+r.effect.changed.length+' 格'+o.sense+'。');
  refresh();
 }
 const syntax=colors.length>5?'A0～A12、B0～B12 固定试片时刻，X 放开':'P 轻音、F 重音、X 休止';
 const guide='左上 0,0，右下 '+(cols-1)+','+(rows-1)+'。'+syntax+'。'+(wire?'同组点连线':'同组逐点落音')+'，分号分组。';
 const writing='line 写你自己的格子，例如 '+example+'。只写 留 就原样交还。可在 | 后说话。';
 find('how').textContent=guide+'例如 '+example;
 function editor(open){
  find('edit').hidden=!open;
  if(open){draft.focus();draft.select()}
 }
 draft.value=example;
 find('pen').onclick=()=>editor(find('edit').hidden);
 find('again').onclick=()=>{draft.value=borrow;editor(true)};
 find('put').onclick=()=>{if(!waiting&&!o.busy())receive(draft.value.trim(),false)};
 // A return to this page is not a new click or an implicit retry.
 find('stop').onclick=()=>{world.cancel();waiting=false;o.lock(false);say('已收回。这次迟到的回音不会落笔。');refresh()};
 pass.onclick=async()=>{
  if(inFlight||o.busy())return;
  sync();
  const last=world.check('guest');
  const state=o.view(restored?restoredCells:last?.facts.after)+'\n'+report(last);
  const rules=o.rules+guide+(plan?' 上回接笔开头 '+plan.slice(0,65):'');
  const card={rules,state,moves:[],write:writing};
  if(state.length>560||rules.length>300||writing.length>160){say('纸面摘要太长，这次没有递出。');return}
  const ticket=world.offer('guest');
  savable=false;waiting=inFlight=true;o.lock(true);refresh();say('递出了这张纸。可以收回，晚来的笔不会覆盖你的改动。');
  let reply;
  try{reply=await window.lilithStage.play(card)}catch(_){}
  inFlight=false;
  if(!waiting){refresh();return}
  waiting=false;o.lock(false);
  if(typeof reply?.line==='string'&&reply.line.trim())receive(reply.line.trim(),ticket);
  else{world.answer(ticket);say('这次没有落笔，仍是你手里的那一版。');refresh()}
 };
 function pack(){
  let s='';
  for(const v of cells)s+=v.toString(36);
  return width+','+rows*scale+','+o.mode()+','+s;
 }
 function restore(s,origin){
  const row=s.split(',');
  if(row.length!==4||+row[0]!==width||+row[1]!==rows*scale||row[3].length!==cells.length||!/^[0-9a-z]+$/.test(row[3])||!o.accept(row[2]))return false;
  const a=Uint8Array.from(row[3],x=>parseInt(x,36));
  if(a.some(x=>x>=colors.length))return false;
  borrow=plan='';restored=origin;restoredCells=a;savable=false;
  world.restore(shown={a,mode:row[2]});
  o.commit(a,new Set(),row[2]);refresh();return true;
 }
 find('save').onclick=async()=>{
  if(waiting||!savable||o.busy())return;
  const summary=o.name+'。'+report()+'另夹收下时的格子，翻同版可接着改。',snap=pack();
  savable=false;refresh();
  let ok=false;try{ok=(await stage.keep(summary,snap))?.ok}catch(_){}
  say(ok?'已收进合玩信笺，存下的是点按钮那一刻。':'没收到保存回执，请翻信笺核对。');
 };
 find('book').onclick=async()=>{
  if(waiting||o.busy())return;
  if(sheets.childNodes.length){sheets.replaceChildren();return}
  let list;try{list=await stage.cards()}catch(_){}
  if(!list?.ok){say('这次没翻到信笺。');return}
  for(const item of list.cards.filter(c=>c.sheet)){
   const b=document.createElement('button');
   b.textContent='接着改 · '+new Date(item.at).toLocaleString()+'　'+item.text;
   b.onclick=async()=>{
    if(inFlight||o.busy())return;
    const v=world.version;
    let old;try{old=await stage.restoreSheet(item.id)}catch(_){}
    if(inFlight||o.busy()||world.version!==v){say('手上这版变了，没换纸。');return}
    const ok=old?.ok&&restore(old.sheet,'从同版信笺取回');
    say(ok?'已从信笺取回，可撤销取回。旧信笺没改。':'这份信笺不可用，没换纸。');
   };
   const remove=document.createElement('button');remove.textContent='取下';
   remove.onclick=async()=>{if((await stage.discard(item.id))?.ok){remove.remove();b.remove();say('已取下信笺。手里的格子没有变。')}};
   sheets.append(b,remove);
  }
  if(!sheets.childNodes.length)say('没翻到夹着格子的信笺。');
 };
 // The local copy is just cells. Reopening it never attributes a turn.
 if(!native){
  const details=document.createElement('details');
  details.innerHTML='<summary>带走格子，或从抄本接着改</summary><p>复制这一小段，下次在同一页贴回。只带格子，不带话。</p><textarea id="clip" rows="2"></textarea><button id="copy">取当前抄本</button><button id="paste">用这份抄本</button>';
  board.append(details);
  find('copy').onclick=()=>{find('clip').value=o.name+'/'+pack();find('clip').select()};
  find('paste').onclick=()=>{const s=find('clip').value.trim(),p=o.name+'/';say(s.startsWith(p)&&restore(s.slice(p.length),'本机抄本')?'从本机抄本接回。':'这份抄本不合用。')};
 }
 refresh();
 return refresh;
}
