import { client } from "./client.js";
import { graphics } from './webgl.js';
const canvas = document.querySelector('canvas'), loading = document.querySelector('#loading');
function fail(e) {
    console.error(e.message, e.stack || e);
    loading.style.display='grid';
    loading.textContent='Could not start type!beat. '+String(e).split('\n')[0];
}
try {
    const gpu = graphics(canvas);
    const {dotnet} = await import('./_framework/dotnet.js');
    const runtime = await dotnet.withConfig({onDownloadResourceProgress:(done,total)=>{
        const bar = document.querySelector('progress');
        bar.max=total;
        bar.value=done;
    }}).create();
    runtime.setModuleImports("webgl",gpu);
    const services = client(gpu);
    runtime.setModuleImports("client",services);
    const {Player} = await runtime.getAssemblyExports("Typebeat.Play.dll");
    await Player.Start(...await gpu.image(-1, Player.Background()));
    await services.connect(Player);
    const start = performance.now();
    function frame(now) {
        try {
            const scale = Math.min(devicePixelRatio,2);
            const w = Math.round(innerWidth*scale), h = Math.round(innerHeight*scale);
            if (w!==canvas.width || h!==canvas.height) { canvas.width=w; canvas.height=h; }
            gpu.begin();
            Player.Frame(now-start,w,h,services.clock());
            loading.style.display='none';
            requestAnimationFrame(frame);
        } catch(e) { fail(e); }
    }
    for (const [event,action] of Object.entries({pointermove:0,pointerdown:1,pointerup:-1,pointercancel:-1}))
        canvas.addEventListener(event,e=>{
            if(e.isPrimary) Player.Pointer(e.clientX*canvas.width/innerWidth,e.clientY*canvas.height/innerHeight,action);
        });
    requestAnimationFrame(frame);
} catch(e) { fail(e); }
