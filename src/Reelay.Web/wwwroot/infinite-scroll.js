// Calls dotNetRef.OnVisible() while `element` is (nearly) in view. Used by the InfiniteScroll component.
export function observe(element, dotNetRef) {
    const observer = new IntersectionObserver(entries => {
        if (entries.some(e => e.isIntersecting)) dotNetRef.invokeMethodAsync('OnVisible');
    }, { rootMargin: '0px 0px 600px 0px' }); // start loading before the user hits the bottom
    observer.observe(element);

    return {
        // The observer only fires on changes; after new items arrive and the sentinel is still in view
        // (short page, tall screen) it has to be re-armed to fire again.
        recheck() {
            observer.unobserve(element);
            observer.observe(element);
        },
        dispose() {
            observer.disconnect();
        },
    };
}
