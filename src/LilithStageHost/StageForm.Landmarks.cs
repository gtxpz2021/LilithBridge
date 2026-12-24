namespace LilithStageHost;

internal sealed partial class StageForm
{
    // The same visible-pixel measurement is available to authored programs
    // and to the optional geometry guide on a workbench read.
    private const string Landmarks = @"/* Input: row-major RGBA bytes. Coordinates are inclusive [x,y] on the source.
   c = component pixel nearest its centroid; rgba is sampled there. */
function landmarks(rgba, width, height) {
  const w=width, h=height, n=w*h;
  if (!Number.isInteger(w)||!Number.isInteger(h)||w<1||h<1||w>1600||h>1600||rgba.length!==4*n) return [];

  // Quantize over white, keeping the original pixels for point samples.
  const bins=new Uint16Array(n), counts=new Uint32Array(32768), keys=[];
  for (let i=0,j=0;i<n;i++,j+=4) {
    if (rgba[j+3]<32) continue;
    const a=rgba[j+3]/255, b=255*(1-a);
    const k=((a*rgba[j]+b)>>3)<<10 | ((a*rgba[j+1]+b)>>3)<<5 | ((a*rgba[j+2]+b)>>3);
    if (!counts[k]++) keys.push(k);
    bins[i]=k;
  }
  const delta=(a,b)=>Math.max(Math.abs((a>>10)-(b>>10)),Math.abs((a>>5&31)-(b>>5&31)),Math.abs((a&31)-(b&31)));
  keys.sort((a,b)=>counts[b]-counts[a]);
  const palette=[], label=new Uint8Array(32768);
  for (const k of keys) {
    let d=Infinity, best=0;
    for (let j=0;j<palette.length;j++) {
      const t=delta(k,palette[j]);
      if (t<d) { d=t; best=j+1; }
    }
    if (d>3 && palette.length<32 && counts[k]>=4) best=palette.push(k);
    label[k]=best;
  }

  // Four-connected components. Keep the edge contrast separate from area.
  const marks=new Uint8Array(n), q=new Int32Array(n), found=[];
  for (let i=0;i<n;i++) if (rgba[4*i+3]>=32) marks[i]=label[bins[i]];
  for (let i=0;i<n;i++) {
    const id=marks[i];
    if (!id) continue;
    let sx=0,sy=0,x0=w,x1=-1,y0=h,y1=-1,count=1,edges=0,contrast=0,border=0;
    marks[i]=0; q[0]=i;
    for (let j=0;j<count;j++) {
      const p=q[j], x=p%w, y=(p/w)|0;
      sx+=x; sy+=y; x0=Math.min(x,x0); x1=Math.max(x,x1); y0=Math.min(y,y0); y1=Math.max(y,y1);
      for (let k=0;k<4;k++) {
        if ((k===0 && x===0)||(k===1 && x===w-1)||(k===2 && y===0)||(k===3 && y===h-1)) { border++; continue; }
        const r=p+(k===0?-1:k===1?1:k===2?-w:w);
        if (marks[r]===id) { q[count++]=r; marks[r]=0; }
        else if (rgba[4*r+3]<32 || label[bins[r]]!==id) {
          edges++; contrast+=rgba[4*r+3]<32?31:delta(bins[p],bins[r]);
        }
      }
    }
    if (count<Math.max(16,n/50000)||count>n*.45||!edges||border>edges*.25||x1-x0===w-1||y1-y0===h-1||x1-x0<2||y1-y0<2) continue;
    const strength=contrast/edges;
    if (strength<1.6) continue;
    const margin=Math.min(x0/w,(w-1-x1)/w,y0/h,(h-1-y1)/h);
    const compact=Math.min(1,6*Math.sqrt(count)/edges);
    const score=count**.4*Math.sqrt(strength)*compact**.75*Math.min(1,.05+6*margin);
    if (found.length===4 && score<=found[3].score) continue;
    const cx=sx/count,cy=sy/count;
    let top,bottom,left,right,c,dist=Infinity;
    for (let j=0;j<count;j++) {
      const p=q[j], x=p%w, y=(p/w)|0, d=(x-cx)**2+(y-cy)**2;
      if (d<dist) { c=p; dist=d; }
      if (y===y0&&(top===undefined||Math.abs(x-cx)<Math.abs(top-cx))) top=x;
      if (y===y1&&(bottom===undefined||Math.abs(x-cx)<Math.abs(bottom-cx))) bottom=x;
      if (x===x0&&(left===undefined||Math.abs(y-cy)<Math.abs(left-cy))) left=y;
      if (x===x1&&(right===undefined||Math.abs(y-cy)<Math.abs(right-cy))) right=y;
    }
    const points={c:[c%w,(c/w)|0],rgba:Array.from(rgba.slice(4*c,4*c+4)),
                  t:[top,y0],b:[bottom,y1],l:[x0,left],r:[x1,right]};
    found.push({score,points});
    found.sort((a,b)=>b.score-a.score);
    if (found.length>4) found.pop();
  }
  return found.filter(a=>a.score>=found[0].score*.10).map(a=>a.points);
}
";
}
