// Drag-to-scroll for .carousel-track. Delegated on document, so it also covers tracks Blazor renders later.
(() => {
    const DRAG_THRESHOLD = 5; // px before a press counts as a drag (below it, the click goes through)
    let track = null;
    let startX = 0;
    let startScroll = 0;
    let dragging = false;
    let suppressClick = false;

    document.addEventListener('pointerdown', e => {
        // Touch and pen scroll natively; only the mouse needs help.
        if (e.pointerType !== 'mouse' || e.button !== 0) return;
        const t = e.target.closest?.('.carousel-track');
        if (!t) return;
        track = t;
        startX = e.clientX;
        startScroll = t.scrollLeft;
        dragging = false;
    });

    document.addEventListener('pointermove', e => {
        if (!track) return;
        const dx = e.clientX - startX;
        if (!dragging && Math.abs(dx) < DRAG_THRESHOLD) return;
        if (!dragging) {
            dragging = true;
            track.classList.add('dragging');
        }
        track.scrollLeft = startScroll - dx;
    });

    const end = () => {
        if (!track) return;
        if (dragging) {
            // The mouseup after a drag would "click" the card under the pointer.
            suppressClick = true;
            setTimeout(() => { suppressClick = false; }, 0);
            track.classList.remove('dragging');
        }
        track = null;
        dragging = false;
    };
    document.addEventListener('pointerup', end);
    document.addEventListener('pointercancel', end);

    document.addEventListener('click', e => {
        if (suppressClick) {
            e.preventDefault();
            e.stopPropagation();
        }
    }, true);

    // Stops the browser's own link/image drag ghost.
    document.addEventListener('dragstart', e => {
        if (e.target.closest?.('.carousel-track')) e.preventDefault();
    });
})();
