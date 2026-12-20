// Only browser services live here. The managed client owns the display and judgement timeline.
export function client(gpu) {
    let player, audio, gain, source, buffer, origin = 0, position = 0, serial = 0;
    let currentId, currentPackage, coverId, coverTimer;
    const covers = new Map();
    const samples = new Map();
    const picker = document.createElement('input');
    picker.type = 'file';
    picker.accept = '.typb,.osz';
    picker.hidden = true;
    document.body.append(picker);
    const notice = document.createElement('div');
    notice.className = 'notice';
    document.body.append(notice);
    let timeout;
    const say = message => {
        notice.textContent = message;
        clearTimeout(timeout);
        timeout = setTimeout(()=>notice.textContent='',5500);
    };
    const read = (key,fallback) => {
        try { return localStorage.getItem(key) ?? fallback; } catch { return fallback; }
    };
    const write = (key,data) => {
        try { localStorage.setItem(key,data); } catch { say('Browser storage is unavailable.'); }
    };
    let [level,latency] = read('typebeat.options','60,0').split(',');
    function unlock() {
        if (!audio) {
            audio = new AudioContext({latencyHint:'interactive'});
            gain = audio.createGain();
            gain.gain.value = Number(level)/100;
            gain.connect(audio.destination);
        }
        if (audio.state !== 'running') audio.resume().catch(()=>say('Tap to enable audio.'));
    }
    for (const event of ['pointerdown','keydown']) window.addEventListener(event,unlock,{capture:true});

    const db = new Promise((resolve,reject)=>{
        const request = indexedDB.open('typebeat-player',2);
        request.onupgradeneeded = ()=>{
            if (!request.result.objectStoreNames.contains('sets')) request.result.createObjectStore('sets');
            request.result.createObjectStore('index');
        };
        request.onerror = ()=>reject(request.error);
        request.onsuccess = ()=>resolve(request.result);
    }).catch(()=>null);
    async function store(table,method,...args) {
        const database = await db;
        if (!database) throw Error('No database');
        return new Promise((resolve,reject)=>{
            const request = database.transaction(table,method==='put'?'readwrite':'readonly').objectStore(table)[method](...args);
            request.onsuccess = ()=>resolve(request.result);
            request.onerror = ()=>reject(request.error);
        });
    }
    async function open(file) {
        if (!file) return;
        try {
            if (file.size > 128*1024*1024) throw Error('Sets must be smaller than 128 MiB.');
            const bytes = new Uint8Array(await file.arrayBuffer());
            const id = 'local-' + file.size + '-' + file.lastModified + '-' + encodeURIComponent(file.name);
            const metadata = player.Import(id,bytes,true);
            stop();
            currentId = id;
            currentPackage = bytes;
            try { await store('sets','put',file,id); await store('index','put',metadata,id); }
            catch { say('Loaded in memory. Browser storage is unavailable.'); }
        } catch(e) { say('Import failed. '+e.message); }
    }
    picker.onchange = ()=>{ open(picker.files[0]); picker.value=''; };

    async function packageFor(id) {
        if (id === currentId) return currentPackage;
        const file = await store('sets','get',id);
        const bytes = new Uint8Array(await file.arrayBuffer());
        currentId = id;
        currentPackage = bytes;
        return bytes;
    }
    async function loadCover(value) {
        const [ticket,key,set] = value.split(',');
        if (key==='practice') return;
        let data;
        if (key==='online') {
            const url=covers.get(Number(set));
            if (!url || !url.startsWith('/covers/')) return;
            const response=await fetch(url);
            if (!response.ok) return;
            data=await response.arrayBuffer();
        } else {
            data=player.ExtractCover(await packageFor(key));
            if (!data.length) return;
        }
        const id=-Number(ticket)-1;
        const size=await gpu.image(id,data);
        if (player.Cover(Number(ticket), ...size)) {
            if (coverId) gpu.remove(coverId);
            coverId=id;
        } else gpu.remove(id);
    }
    function practice() {
        // A short original click track on a 120 BPM grid for the bundled practice chart.
        const rate = audio.sampleRate;
        const track = audio.createBuffer(1,27*rate,rate);
        const wave = track.getChannelData(0);
        const notes = [220,329.63,440,493.88,392,329.63,293.66,246.94];
        for(let beat=0;beat<54;beat++) {
            const f = notes[beat%notes.length];
            for(let i=0;i<rate*.45;i++) {
                const t=i/rate;
                wave[Math.round(beat*rate/2)+i] = Math.min(1,t*150)*(
                    .17*Math.sin(2*Math.PI*t*f)*Math.exp(-9*t) +
                    .06*Math.sin(4*Math.PI*t*f)*Math.exp(-16*t) +
                    (beat%2===0 ? .26*Math.sin(2*Math.PI*t*(95-62*t))*Math.exp(-18*t) : 0));
            }
        }
        return track;
    }
    function clock() { return source ? Math.max(0,(audio.currentTime-origin)*1000) : position; }
    function pause() {
        position=clock();
        if (source) { source.stop(); source.disconnect(); source=null; }
    }
    function stop() { ++serial; pause(); position=0; buffer=null; }
    function resume() {
        if (!buffer || source) return;
        source=audio.createBufferSource();
        source.buffer=buffer;
        source.connect(gain);
        const start=audio.currentTime+.035;
        origin=start-position/1000;
        source.start(start,Math.min(position/1000,buffer.duration));
    }
    async function load(spec) {
        stop();
        const request=serial;
        const [ticket,key,set,diff] = spec.split(',');
        try {
            unlock();
            let osu='', track;
            if (key==='practice') track=practice();
            else if (key==='online') {
                const url='/play/map/'+set+'/';
                const query=Number(diff) ? '?diff='+diff : '';
                const [chart,sound] = await Promise.all([fetch(url+'osu'+query),fetch(url+'audio'+query)]);
                if (!chart.ok || !sound.ok) throw Error('This difficulty is unavailable.');
                osu=await chart.text();
                track=await audio.decodeAudioData(await sound.arrayBuffer());
            } else {
                const bytes = await packageFor(key);
                if (serial!==request) return;
                const song=player.ExtractAudio(bytes);
                track=await audio.decodeAudioData(song.buffer);
            }
            if (request!==serial || !player.Ready(Number(ticket),osu)) return;
            buffer=track;
            resume();
        } catch(e) {
            if (request!==serial) return;
            console.error(e.stack);
            player.Failed(Number(ticket));
            say('Could not open this song. '+e.message);
        }
    }
    async function sound(name) {
        if (!audio) return;
        if (!samples.has(name)) samples.set(name,audio.decodeAudioData(player.Sample(name).buffer));
        const node=audio.createBufferSource();
        node.buffer=await samples.get(name);
        node.connect(gain);
        node.start();
    }
    function command(name,value) {
        switch(name) {
            case 'import': picker.click(); break;
            case 'classic': location.assign('/play?classic=1'); break;
            case 'exit': location.assign('/'); break;
            case 'download': location.assign('/download'); break;
            case 'fullscreen':
                (document.fullscreenElement ? document.exitFullscreen() : document.documentElement.requestFullscreen())
                    .catch(()=>say('Use your browser’s fullscreen shortcut.'));
                break;
            case 'settings':
                write('typebeat.options',value);
                [level]=value.split(',');
                if(gain) gain.gain.value=Number(level)/100;
                break;
            case 'sound': queueMicrotask(()=>sound(value).catch(()=>{})); break;
            case 'cover':
                clearTimeout(coverTimer);
                coverTimer=setTimeout(()=>loadCover(value).catch(()=>{}),120);
                break;
            case 'load': queueMicrotask(()=>load(value)); break;
            case 'pause': pause(); break;
            case 'resume': resume(); break;
            case 'stop': stop(); break;
            case 'seek': pause(); position=Number(value); resume(); break;
            case 'result': write('typebeat.last',value); break;
        }
    }
    async function connect(api) {
        player=api;
        player.Configure(Number(level),Number(latency));
        for (const map of window.typebeatMaps ?? []) {
            covers.set(map.id,map.cover);
            player.Register(map.id,map.title,map.artist,map.version ?? 'Normal',map.diff ?? 0);
        }
        const query=new URLSearchParams(location.search);
        if (query.has('set')) player.OpenOnline(Number(query.get('set')),Number(query.get('diff')));
        window.addEventListener('dragover',e=>e.preventDefault());
        window.addEventListener('drop',e=>{e.preventDefault();open(e.dataTransfer.files[0]);});
        window.addEventListener('blur',()=>player.Blur());
        window.addEventListener('wheel',e=>player.Scroll(Math.sign(e.deltaY)));
        for (const event of ['compositionupdate','compositionend'])
            window.addEventListener(event,e=>player.Composition(e.data,event==='compositionend',clock()));
        for (const event of ['keydown','keyup']) window.addEventListener(event,e=>{
            if(e.ctrlKey || e.metaKey || e.altKey || e.isComposing || e.repeat) return;
            if(['Tab','Space','Backspace','ArrowRight','ArrowLeft','ArrowUp','ArrowDown'].includes(e.code)) e.preventDefault();
            player.Keyboard(e.code,e.key,event==='keydown',clock());
        });
        const ids=await store('sets','getAllKeys').catch(()=>[]);
        for (const id of ids) {
            try {
                const info=await store('index','get',id);
                if (info) player.Restore(id,info);
                else await store('index','put',player.Import(id,await packageFor(id),false),id);
            }
            catch { say('A saved beatmap could not be restored.'); }
        }
    }
    return {clock,connect,command};
}
