// @ts-nocheck
// The highway behind the headline: five lanes in perspective with gems coming towards the player.
// It stops when it is off screen, when the tab is hidden and with «reduce motion».
const L=['#2fbf5b','#e5404a','#f2c62e','#3b86f0','#f08a2e'],D=['#1d5a37','#632433','#66571f','#203f77','#6d4124'];
const c=document.getElementById('stage') as HTMLCanvasElement,g=c.getContext('2d')!,still=matchMedia('(prefers-reduced-motion:reduce)').matches;
const S=['La','no','che','pren','de','su','voz'],N=Array.from({length:18},(_,i)=>[(i*3+(i>>2))%5,i/18]);
let W,H;const size=()=>{const r=c.getBoundingClientRect(),d=Math.min(devicePixelRatio,2);W=r.width;H=r.height;c.width=W*d;c.height=H*d;g.setTransform(d,0,0,d,0,0)};
const draw=t=>{const m=W<820,vx=m?W*.5:W*.73,vy=m?H*.7:H*.2,bw=m?W*1.15:W*.62,by=H,p=z=>{const k=1/(1+(1-z)*7);return[vy+(by-vy)*k,bw*k]};
const X=(z,l)=>{const[y,w]=p(z);return[vx+(l/5-.5)*w,y]};
g.clearRect(0,0,W,H);
g.fillStyle='#6259b8';g.beginPath();g.moveTo(vx,vy-H*.5);g.lineTo(vx+bw*.75,H);g.lineTo(vx-bw*.75,H);g.fill();
g.fillStyle='#352d78';g.fillRect(0,H*.88,W,H*.12);
for(let l=0;l<5;l++){g.fillStyle=D[l];g.beginPath();g.moveTo(...X(-1,l));g.lineTo(...X(1,l));g.lineTo(...X(1,l+1));g.lineTo(...X(-1,l+1));g.fill()}
g.strokeStyle='#ffffff77';for(let i=0;i<12;i++){const z=((i/12+t*.12)%1)*2-1;g.lineWidth=1+Math.max(z,0)*2;g.beginPath();g.moveTo(...X(z,0));g.lineTo(...X(z,5));g.stroke()}
const gem=(l,z,ring)=>{const[x,y]=X(z,l+.5),w=p(z)[1]/5*.42;const e=(dy,k,f)=>{g.fillStyle=f;g.beginPath();g.ellipse(x,y+dy*w,w*k,w*k*.5,0,0,7);g.fill()};
if(!ring)e(.24,1,'#0e0b22');e(0,1,'#fff');e(0,.84,ring?D[l]:L[l]);e(ring?0:-.08,.4,ring?L[l]:'#fff')};
for(let l=0;l<5;l++)gem(l,.86,1);
N.map(([l,o])=>[l,((o+t*.12)%1)*1.85-1]).sort((a,b)=>a[1]-b[1]).forEach(a=>gem(a[0],a[1]));
g.font=`700 ${m?20:26}px "Rubik Variable",sans-serif`;g.textAlign='center';const k=Math.floor(t*1.6)%S.length;
const sy=m?vy-26:vy+4,sp=62;if(!m)S.forEach((s,i)=>{const x=vx+(i-3)*sp,y=sy-[0,14,26,34,24,10,20][i];g.fillStyle=i===k?'#ffb0d8':'#fff';g.fillText(s,x,y);g.beginPath();g.roundRect(x-sp*.4,y+8,sp*.8,8,4);g.fill()})};
let on=true,raf=0,clock=2,last=0;
const go=ms=>{raf=0;clock+=Math.min((ms-last)/1000,.1);last=ms;draw(clock);run()};
const run=()=>{if(on&&!still&&!raf)raf=requestAnimationFrame(go)};
new IntersectionObserver(e=>{on=e[0].isIntersecting;run()}).observe(c);
addEventListener('resize',()=>{size();draw(clock)});
size();draw(clock);run();
