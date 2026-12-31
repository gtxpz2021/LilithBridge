// Node + Playwright. Argument is the Bridge folder printed by Test-SunTrial.
// Drive the production injected JS on the actual generated files, with a
// synthetic WebView message sink. Native playback and storage have separate tests.
const { chromium } = require('playwright');
const { pathToFileURL } = require('node:url');
const fs = require('node:fs'), path = require('node:path'), assert = require('node:assert/strict');
const root = path.resolve(process.argv[2]);
const binding = fs.readFileSync(path.join(root,'binding.js'),'utf8');
async function exercise(browser,file,isMusic) {
 const page = await browser.newPage({viewport:{width:880,height:756}});
 const errors=[];
 page.setDefaultTimeout(4000);
 page.on('pageerror',e=>errors.push(e.message));
 page.on('request',r=>{if(!r.url().startsWith('file:'))errors.push(r.url())});
 const init='('+function(){
  const listeners=[];
  window.chrome ||= {};
  window.sent=[];
  window.chrome.webview={
   addEventListener(name,fn){if(name==='message')listeners.push(fn)},
   postMessage(m){if(m.startsWith('!play:')||m.startsWith('!book:'))sent.push(m)}
  };
  window.incoming=data=>listeners.forEach(fn=>fn({data}));
 }.toString()+')();'+binding;
 await page.addInitScript({content:init});
 const url=pathToFileURL(path.resolve(root,'empty/LilithRoom/creations',file)).href;
 await page.goto(url);
 const press=id=>page.locator('#'+id).click();
 async function dispatch(id,kind,reply) {
  await press(id);
  const raw=await page.evaluate(()=>window.sent.shift());
  const parsed=raw.match(/^!(play|book):c{32}:(\d+):(.*)$/);
  assert(parsed && parsed[1]===kind);
  const payload=JSON.parse(parsed[3]);
  const msg={kind:kind==='play'?'play_result':'cards_result',id:Number(parsed[2])};
  if(kind==='play')msg.answer=reply===null?null:{move:'',line:reply};
  else msg.result=reply;
  await page.evaluate(x=>incoming(x),msg);
  return payload;
 }
 assert.deepEqual(await page.evaluate(()=>sent),[]);
 assert.equal(await page.evaluate(async()=>!!(await lilithStage.restoreSheet('a'.repeat(32))).ok),false);
 const plan=isMusic?'P 4,4;F 8,1':'B0 4,4 17,4';
 const first=await dispatch('pass','play',plan+'|first');
 assert(first[1].length<=560 && first[0].length<=300 && first[2].length===0);
 assert(await page.locator('#again').isVisible());
 await press('again');assert.equal(await page.inputValue('#line'),plan);
 // A0 and B0 share the exact same initial blue on this real pair of films.
 // Switch the source of 25 cells without taking away any visible stroke.
 await page.locator('#line').fill(isMusic?'X 4,4':'A0 6,4');
 await press('put');
 const kept=await dispatch('save','book',{ok:true,cards:[]});
 assert.equal(kept[0],'keep');
 assert.equal(kept[2].split(',')[3].length,isMusic?128:9000);
 assert(kept[1].includes(isMusic?'又有1格不同':'又有25格不同'));
 const image=()=>page.evaluate(()=>document.querySelector('#paper')?.toDataURL()||
  [...document.querySelectorAll('#score button')].map(b=>b.dataset.v).join(''));
 const previous=await image();
 const second=await dispatch('pass','play','留');
 assert(second[1].includes(isMusic?'仍同值1格':'仍同值325格'));
 if(!isMusic){
  const effect=/当时(\d+)格蓝度变化。其中现在仍同色(\d+)格/.exec(second[1]);
  assert(effect && Number(effect[1])>0 && effect[1]===effect[2],second[1]);
 }
 assert(await image()===previous);
 await page.reload();
 const id='d'.repeat(32);
 const offered=await dispatch('book','book',{ok:true,cards:[{sheet:true,id,at:new Date(0),text:kept[1]}]});
 assert.equal(offered[0],'cards');
 await page.evaluate(()=>document.querySelector('#sheets button').id='restore');
 assert.deepEqual(await dispatch('restore','book',{ok:true,sheet:kept[2]}),['sheet',id]);
 assert(await image()===previous);
 const restored=await dispatch('pass','play',null);
 assert(restored[1].includes('从同版信笺取回') && restored[1].includes('相比有0格不同'));
 assert(await image()===previous);
 await press('pass');
 const seq=await page.evaluate(()=>Number(sent.shift().split(':')[2]));
 await press('stop');
 await press('clear');
 const cleared=await image();
 assert(cleared!==previous);
 await page.evaluate(([id,line])=>incoming({kind:'play_result',id,answer:{move:'',line}}),[seq,plan]);
 assert(await image()===cleared);
 assert.deepEqual(errors,[]);
 console.log('PASS',file,'first hand, borrowing, handback, save, reload, declined and late replies');
 await page.close();
}
(async()=>{
 const browser=await chromium.launch({headless:true,executablePath:process.env.CHROME||'C:/Program Files/Google/Chrome/Application/chrome.exe',args:['--disable-background-networking']});
 try {
  await exercise(browser,'两小节.html',true);
  await exercise(browser,'把日落缝进潮水里.html',false);
 } finally {await browser.close()}
})().catch(e=>{console.error(e.stack.slice(0,750));process.exitCode=1});
