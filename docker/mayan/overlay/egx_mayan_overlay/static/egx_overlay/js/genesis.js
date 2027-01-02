'use strict';

/* EGX Genesis overlay behaviour for Mayan lists (ADR-0059): no fork, local only. */
(function () {
    // ---- List filter: the date and "Signed only" choices apply at once ----
    document.addEventListener('change', function (event) {
        if (event.target.matches('.egx-list-filter-auto')) {
            $(event.target.form).trigger('submit');
        }
    });

    document.addEventListener('click', function (event) {
        const clear = event.target.closest('.egx-list-filter-clear');
        if (!clear) return;
        for (const field of clear.form.querySelectorAll('input[type="search"], select')) field.value = '';
        for (const field of clear.form.querySelectorAll('input[type="checkbox"]')) field.checked = false;
        $(clear.form).trigger('submit');
    });

    // ---- Document preview: page through the clicked document ----
    // Mayan puts every thumbnail of a list in one gallery, so "next" showed the next document's
    // first page. Open the clicked document's own pages instead.
    const PAGE_IMAGE = /^(.*\/documents\/\d+\/(?:versions|files)\/\d+\/pages\/)(\d+)\/image\//;
    const RETRY_DELAYS_MS = [500, 1500, 3000];
    let opening = false;

    // Mayan refuses a page image while it is rendering the same one for someone else, so a failed
    // image is requested again before Fancybox shows its error message.
    function retryFailedImages(instance) {
        const showError = instance.setError;
        instance.setError = function (slide) {
            const attempt = slide.egxAttempt || 0;
            if (slide.type !== 'image' || attempt >= RETRY_DELAYS_MS.length) {
                showError.call(instance, slide);
                return;
            }
            slide.egxAttempt = attempt + 1;
            setTimeout(function () {
                if (instance.isClosing || !slide.$content) return;
                $(slide.$image).remove();
                instance.setBigImage(slide);
            }, RETRY_DELAYS_MS[attempt]);
        };
    }

    async function pagesOf(href) {
        const url = new URL(href, window.location.href);
        const match = PAGE_IMAGE.exec(url.pathname);
        if (!match || url.origin !== window.location.origin) return null;

        const pages = [];
        let next = match[1] + '?page_size=100';
        while (next) {
            const response = await fetch(next, {credentials: 'same-origin'});
            if (!response.ok) return null;
            const body = await response.json();
            pages.push(...body.results);
            // Mayan returns an absolute link, which can name another host behind a proxy.
            const link = body.next && new URL(body.next, window.location.href);
            next = link ? link.pathname + link.search : null;
        }
        const index = pages.findIndex(function (page) { return String(page.id) === match[2]; });
        return index < 0 ? null : {index: index, pages: pages};
    }

    async function openPreview(anchor) {
        let found = null;
        try {
            found = await pagesOf(anchor.href);
        } catch (error) {
            // The clicked page alone is still useful.
        }
        const sources = found
            ? found.pages.map(function (page) {
                const url = new URL(page.image_url, window.location.href);
                return url.pathname + url.search;
            })
            : [anchor.href];
        const caption = anchor.getAttribute('data-caption');
        $.fancybox.open(
            sources.map(function (source) {
                return {opts: {caption: caption}, src: source, type: 'image'};
            }),
            {
                afterShow: function (instance) {
                    $('a.a-caption').off('click').on('click', function () { instance.close(true); });
                },
                animationDuration: 100,
                animationEffect: 'fade',
                buttons: ['fullScreen', 'close'],
                hash: false,
                idleTime: false,
                infobar: true,
                loop: false,
                onInit: retryFailedImages
            },
            found ? found.index : 0
        );
    }

    // Capture phase: it has to run before Fancybox's own handler on the document.
    document.addEventListener('click', function (event) {
        const anchor = event.target.closest('a.fancybox[data-fancybox="document_list"]');
        if (!anchor || event.button !== 0 || event.ctrlKey || event.metaKey || event.shiftKey) return;
        event.preventDefault();
        event.stopImmediatePropagation();
        if (opening) return;
        opening = true;
        openPreview(anchor).finally(function () { opening = false; });
    }, true);
})();
