// The website supplies searchable, cursor-paged metadata. Only the chosen
// beatmap set is imported, by the game itself.
export function mountSongs(onPick) {
    const dialog = document.getElementById('songs');
    if (!dialog) return; // standalone WebAssembly build
    const search = dialog.querySelector('input');
    const sort = dialog.querySelector('select');
    const list = dialog.querySelector('.song-list');
    const more = dialog.querySelector('.more-songs');
    const count = dialog.querySelector('.song-count');
    const close = dialog.querySelector('.close-songs');
    let next, request, debounce;

    function element(tag, text, className) {
        const node = document.createElement(tag);
        if (className) node.className = className;
        if (text) node.textContent = text;
        return node;
    }

    function row(song) {
        const details = element('details');
        const summary = element('summary', '', 'song-line');
        const cover = element('img');
        cover.alt = '';
        cover.loading = 'lazy';
        cover.src = song.cover || '/favicon.png';
        cover.onerror = () => { cover.onerror = null; cover.src = '/favicon.png'; };
        const info = element('div', '', 'song-info');
        info.append(element('strong', song.title), element('small', song.artist + ' · mapped by ' + song.creator));
        const label = [song.status, song.explicitContent && 'Explicit'].filter(Boolean).join(' · ');
        summary.append(cover, info, element('span', label, 'song-label'));
        details.append(summary);
        for (const diff of song.difficulties) {
            const link = element('a', '', 'song-diff');
            link.href = '/play?' + new URLSearchParams({ set: song.id, diff: diff.id });
            link.setAttribute('aria-label', 'Play ' + song.title + ' — ' + diff.name);
            const stars = element('strong', '★ ' + diff.stars);
            stars.style.color = diff.colour;
            link.append(stars, element('span', diff.name));
            if (diff.wpm) link.append(element('small', diff.wpm + ' WPM'));
            link.append(element('b', 'Play ›'));
            link.addEventListener('click', e => {
                if (e.metaKey || e.ctrlKey || e.shiftKey || e.altKey) return;
                e.preventDefault();
                dialog.close();
                history.replaceState(null, '', link.href);
                onPick(song.id, diff.id, song.title);
            });
            details.append(link);
        }
        return details;
    }

    async function load(url) {
        request?.abort();
        const controller = request = new AbortController();
        more.hidden = true;
        count.textContent = 'Loading songs…';
        try {
            const response = await fetch(url, { signal: controller.signal });
            if (!response.ok) throw new Error('Song listing HTTP ' + response.status);
            const data = await response.json();
            if (controller.signal.aborted) return;
            list.append(...data.songs.map(row));
            if (data.total === 1) list.firstElementChild.open = true;
            count.textContent = data.total
                ? data.total.toLocaleString() + (data.total === 1 ? ' song' : ' songs') + ' · Select a difficulty to play'
                : (search.value.trim() ? 'No songs matched your search.' : 'No playable songs are available yet.');
            next = data.next;
            more.textContent = 'Show more';
            more.hidden = !next;
        } catch (error) {
            if (controller.signal.aborted) return;
            count.textContent = 'Could not load songs.';
            next = url;
            more.textContent = 'Try again';
            more.hidden = false;
        }
    }

    function reset(delay = 0) {
        request?.abort();
        clearTimeout(debounce);
        list.replaceChildren();
        more.hidden = true;
        count.textContent = 'Searching…';
        const query = new URLSearchParams({ mode: 'play', q: search.value.trim(), s: sort.value });
        debounce = setTimeout(() => load('/beatmapsets?' + query), delay);
    }

    for (const button of document.querySelectorAll('.open-songs')) {
        button.addEventListener('click', () => {
            dialog.showModal();
            search.focus();
            if (!list.childElementCount) reset();
        });
    }
    close.addEventListener('click', () => dialog.close());
    dialog.addEventListener('click', e => {
        if (e.target !== dialog) return;
        const bounds = dialog.getBoundingClientRect();
        if (e.clientX < bounds.left || e.clientX > bounds.right ||
            e.clientY < bounds.top || e.clientY > bounds.bottom) dialog.close();
    });
    search.addEventListener('input', () => reset(220));
    sort.addEventListener('change', () => reset());
    more.addEventListener('click', () => load(next));
}
