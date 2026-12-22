/*
 * Scryer's injected CSS. Kept minimal on purpose: layout/spacing only where
 * needed, colors/typography come from the active Jellyfin theme (or the
 * server's custom CSS) via Jellyfin's own classes (.dialog, .navMenuOption,
 * .raised, etc.) rather than anything hardcoded here.
 */
(function () {
    'use strict';

    var STYLE = '' +
        '.scryerAppBarLink.scryerNavActive{background:rgba(128,128,128,.24)}' +
        '.scryerPageHeader{display:flex;align-items:flex-end;flex-wrap:wrap;gap:0 2em;margin:0 0 1.5em;border-bottom:1px solid rgba(128,128,128,.3)}' +
        '.scryerBrand{display:flex;align-items:center;gap:.5em;padding:.5em 0 .7em;font-size:1.35em;font-weight:600;line-height:1}' +
        '.scryerBrand img{display:block;width:1.35em;height:1.35em}' +
        '.scryerPageTabs{display:flex;flex-wrap:wrap;gap:.25em;margin-bottom:-1px}' +
        '.scryerPageTab{display:inline-flex;align-items:center;gap:.45em;padding:.7em .9em;border-bottom:2px solid transparent;border-radius:.4em .4em 0 0;color:inherit;font-weight:600;text-decoration:none;opacity:.7}' +
        '.scryerPageTab:hover,.scryerPageTab:focus-visible{opacity:1;background:rgba(128,128,128,.16)}' +
        '.scryerPageTabActive{opacity:1;border-bottom-color:#00a4dc}' +
        '.scryerPageTabIcon{display:block;width:1.25em;height:1.25em}' +
        '@media(max-width:40em){.scryerBrand{display:none}.scryerPageTabs{flex-wrap:nowrap;width:100%;overflow-x:auto;scrollbar-width:none}.scryerPageTab{flex:0 0 auto;padding:.7em .5em;font-size:.95em}}' +
        '.scryerPageActive main .mainAnimatedPages~.skinBody{display:none!important}' +
        // Legacy layout: Jellyfin's own section tabs belong to the page underneath, so they are
        // hidden while a Scryer page is open and the page is padded for the shorter header.
        '.scryerPageActive .skinHeader .headerTabs{display:none}' +
        'body.scryerPageActive .scryer-runtime-owned.libraryPage{padding:4.2em 1em 1em!important}' +
        'main .scryer-runtime-owned.libraryPage,body.scryerPageActive main .scryer-runtime-owned.libraryPage{position:relative;padding:1em!important}' +
        // The page tabs already name the page; keep each heading for assistive tech only.
        '.scryerFeatureBody>h1{position:absolute;width:1px;height:1px;margin:-1px;overflow:hidden;clip-path:inset(50%);white-space:nowrap}' +
        '.scryerEmpty{grid-column:1/-1}' +
        // Jellyfin 12's Modern layout no longer themes bare form controls, so Scryer-owned ones are styled here.
        '.scryer-runtime-owned select{appearance:none;-webkit-appearance:none;box-sizing:border-box;max-width:100%;padding:.55em 2.2em .55em .75em;border:1px solid rgba(128,128,128,.45);border-radius:.4em;background:rgba(128,128,128,.16) url("data:image/svg+xml,%3Csvg xmlns=%27http://www.w3.org/2000/svg%27 viewBox=%270 0 24 24%27%3E%3Cpath fill=%27%23aaa%27 d=%27M7 10l5 5 5-5z%27/%3E%3C/svg%3E") no-repeat right .45em center/1.4em;color:inherit;font:inherit;cursor:pointer}' +
        '.scryer-runtime-owned select:focus-visible{outline:2px solid #00a4dc;outline-offset:1px}' +
        '.scryer-runtime-owned select option{background:#202020;color:#fff}' +
        '.scryer-runtime-owned button.raised,.scryer-runtime-owned button[data-action]{box-sizing:border-box;min-height:2.5em;margin:0;padding:.55em 1.2em;border:0;border-radius:.4em;background:rgba(128,128,128,.24);color:inherit;font:inherit;font-weight:600;cursor:pointer}' +
        '.scryer-runtime-owned button.raised{background:#00a4dc;color:#fff}' +
        '.scryer-runtime-owned button.raised:hover,.scryer-runtime-owned button[data-action]:hover{filter:brightness(1.15)}' +
        '.scryer-runtime-owned button.raised:disabled,.scryer-runtime-owned button[data-action]:disabled{cursor:default;opacity:.55;filter:none}' +
        '.scryerModalRequestBtn{margin-top:.4em!important}' +
        '.scryerCategory{margin-top:2em}' +
        '.scryerCategoryTitle{margin:0 0 .65em;font-size:1.15em;font-weight:600}' +
        '.scryerCarousel{position:relative}' +
        '.scryerRow{display:flex;align-items:flex-start;gap:1em;overflow-x:auto;scroll-behavior:smooth;scrollbar-width:none;padding:.25em .15em 1em}' +
        '.scryerRow::-webkit-scrollbar{display:none}' +
        '.scryerCard{appearance:none;-webkit-appearance:none;cursor:pointer;flex:0 0 clamp(130px,10vw,180px);min-width:0;margin:0;padding:0;border:0;border-radius:.65em;background:transparent!important;color:inherit;text-align:left;box-shadow:none!important}' +
        '.scryerCard:focus-visible{outline:2px solid currentColor;outline-offset:4px}' +
        // Centred on the poster (width * 1.5 tall), not the whole row, and only shown while the row is hovered.
        '.scryerCarouselNav{position:absolute;top:calc(.25em + clamp(130px,10vw,180px)*.75);width:40px;height:40px;margin-top:-20px;padding:0;border:0;border-radius:50%;background:rgba(0,0,0,.72);color:#fff;font-size:26px;line-height:36px;text-align:center;cursor:pointer;opacity:0;transition:opacity .15s;z-index:2;box-shadow:0 2px 10px rgba(0,0,0,.5)}' +
        '.scryerCarouselNav[hidden]{display:none}' +
        '.scryerCarousel:hover .scryerCarouselNav,.scryerCarouselNav:focus-visible{opacity:1}' +
        '.scryerCarouselPrev{left:.4em}' +
        '.scryerCarouselNext{right:.4em}' +
        '.scryerCardPoster{width:100%;aspect-ratio:2/3;border-radius:.6em;overflow:hidden;background:rgba(0,0,0,.18);box-shadow:0 5px 16px rgba(0,0,0,.28);transition:transform .16s ease,box-shadow .16s ease}' +
        '.scryerCard:hover .scryerCardPoster,.scryerCard:focus-visible .scryerCardPoster{transform:translateY(-3px);box-shadow:0 10px 24px rgba(0,0,0,.42)}' +
        '.scryerCardPoster img{width:100%;height:100%;display:block;object-fit:cover}' +
        '.scryerCardTitle{margin-top:.55em;padding:0 .1em;font-size:.9em;line-height:1.25;overflow:hidden;display:-webkit-box;-webkit-line-clamp:2;-webkit-box-orient:vertical}' +
        '.scryerCardYear{padding:0 .1em;font-size:.8em;line-height:1.5;opacity:.6}' +
        '.scryerRequestMessage:not(:empty){margin:0 0 .6em}' +
        '.scryerPosterPlaceholder{width:100%;aspect-ratio:2/3;border-radius:.6em;background:rgba(0,0,0,.18);display:flex;align-items:center;justify-content:center;color:rgba(255,255,255,.24)}' +
        '.scryerPlaceholderIcon{display:block;width:2.5em;height:2.5em}' +
        '.scryerRequestRow{display:flex;align-items:center;justify-content:space-between;gap:1em;padding:.6em 0;border-bottom:1px solid rgba(255,255,255,.1)}' +
        '.scryerRequestRow>span:first-child{flex:1 1 12em;min-width:0}' +
        '.scryerRequestActions{display:flex;flex-wrap:wrap;align-items:center;justify-content:flex-end;gap:.5em}' +
        '@media(max-width:40em){.scryerRequestRow{flex-wrap:wrap}.scryerRequestActions{flex:1 1 100%;justify-content:flex-start}}' +
        '.scryerStatus-PENDING{color:#e5a00d}.scryerStatus-APPROVED{color:#4caf50}' +
        '.scryerStatus-REJECTED{color:#f44336}.scryerStatus-CANCELED{color:#888}' +
        '.scryerLoading{display:flex;align-items:center;justify-content:center;min-height:50vh;width:100%}' +
        '.scryerSpinner{width:2.5em;height:2.5em;border-radius:50%;border:.25em solid rgba(255,255,255,.15);border-top-color:#00a4dc;animation:scryerSpin 1s linear infinite}' +
        '@keyframes scryerSpin{to{transform:rotate(360deg)}}' +
        // Background/opacity come from Jellyfin's own .dialogBackdrop.dialogBackdropOpened
        // classes (including any theme/custom-CSS override of them); only layout here.
        '.scryerModalBackdrop{position:fixed;inset:0;z-index:10001}' +
        '.scryerModalBackdrop.hide{display:none}' +
        // Background/text color come from Jellyfin's own .dialog class; only layout/centering
        // here -- centered independently since it's a sibling of the backdrop, not a flex child.
        '.scryerModal{position:fixed;top:50%;left:50%;transform:translate(-50%,-50%);display:flex;gap:1.5em;max-width:44em;width:90%;max-height:85vh;overflow-y:auto;padding:1.5em;z-index:10002}' +
        '.scryerModal.hide{display:none}' +
        '.scryerModalPoster{flex:0 0 10em}' +
        // Shadow so the poster's own edge doesn't disappear into the dialog's near-black background.
        '.scryerModalPoster img,.scryerModalPoster .scryerPosterPlaceholder{width:10em;border-radius:6px;box-shadow:0 4px 18px rgba(0,0,0,.7),0 0 0 1px rgba(255,255,255,.08)}' +
        '.scryerModalBody{flex:1;min-width:0}' +
        // .dialog's inherited text color is ~80% white; bumped for contrast on top of the blur/dark backdrop.
        '.scryerModalTitle{margin:0 0 .2em;color:#fff}' +
        '.scryerModalYear{color:rgba(255,255,255,.65);margin-bottom:.8em}' +
        '.scryerModalOverview{color:rgba(255,255,255,.92);line-height:1.5}' +
        '.scryerModalMessage{margin:.8em 0;min-height:1.2em}' +
        '.scryerModalMessage-success{color:#4caf50}.scryerModalMessage-error{color:#f44336}' +
        '.scryerModalTitle{padding-right:1.4em}' +
        '@media(max-width:40em){.scryerModal{box-sizing:border-box;flex-direction:column;gap:1em;width:94%;max-height:90vh;padding:1.1em}.scryerModalPoster{flex:0 0 auto}.scryerModalPoster img,.scryerModalPoster .scryerPosterPlaceholder{width:6.5em}.scryerPageTabIcon{display:none}}' +
        '.scryerModalClose{position:absolute;top:.5em;right:.5em;background:none;border:none;color:inherit;font-size:1.5em;line-height:1;cursor:pointer;opacity:.7}' +
        '.scryerModalClose:hover{opacity:1}' +
        '.scryerModalRatings{display:flex;flex-wrap:wrap;gap:.5em;margin:.5em 0}' +
        '.scryerRatingBadge{display:inline-flex;align-items:center;gap:.3em;padding:.3em .7em;border-radius:1em;background:rgba(255,255,255,.1);font-size:.85em;color:rgba(255,255,255,.92);text-decoration:none}' +
        '.scryerRatingBadge:hover{background:rgba(255,255,255,.18)}' +
        '.scryerModalLinks{display:flex;flex-wrap:wrap;gap:.5em;margin:.8em 0}' +
        '.scryerLinkBtn{padding:.4em .9em;border-radius:.4em;background:rgba(255,255,255,.1);color:rgba(255,255,255,.92);text-decoration:none;font-size:.85em;text-transform:uppercase;letter-spacing:.03em}' +
        '.scryerLinkBtn:hover{background:rgba(255,255,255,.18)}' +
        '.scryerModalAdminForm{margin:1em 0;display:flex;flex-direction:column;gap:.8em}' +
        '.scryerModalAdminForm.hide{display:none}' +
        '.scryerModalAdminForm .inputLabel{display:block;font-size:.85em;opacity:.75;margin-bottom:.3em}' +
        '.scryerModalAdminForm select{width:100%}' +
        '.scryerMonitoredRow{display:flex;align-items:center;gap:.6em;cursor:pointer}' +
        '.scryerBanner{display:flex;align-items:center;justify-content:space-between;gap:1em;margin:1em 0;padding:.8em 1em;border-radius:.5em}' +
        '.scryerBanner.hide{display:none}' +
        '.scryerBannerWarning{background:rgba(229,160,13,.15);border:1px solid rgba(229,160,13,.4)}' +
        '.scryerBannerClose{background:none;border:none;color:inherit;font-size:1.3em;cursor:pointer;opacity:.7}' +
        '.scryerBannerClose:hover{opacity:1}' +
        // Jellyfin 10.11 ships raw private-use characters in its icon CSS. Re-state the
        // native chrome icons with ASCII escapes so response/theme decoding cannot turn
        // them into visible mojibake. This remains scoped to active Scryer pages and
        // keeps Jellyfin's own icon font, sizing, colors, and button behavior.
        '.scryerPageActive .skinHeader .material-icons.arrow_back:before{content:"\\e5c4"!important}' +
        '.scryerPageActive .skinHeader .material-icons.chevron_left:before{content:"\\e5cb"!important}' +
        '.scryerPageActive .skinHeader .material-icons.home:before,.scryerPageActive .mainDrawer .material-icons.home:before{content:"\\e88a"!important}' +
        '.scryerPageActive .skinHeader .material-icons.menu:before{content:"\\e5d2"!important}' +
        '.scryerPageActive .skinHeader .material-icons.groups:before{content:"\\f233"!important}' +
        '.scryerPageActive .skinHeader .material-icons.music_note:before{content:"\\e405"!important}' +
        '.scryerPageActive .skinHeader .material-icons.cast:before{content:"\\e307"!important}' +
        '.scryerPageActive .skinHeader .material-icons.search:before{content:"\\e8b6"!important}' +
        '.scryerPageActive .skinHeader .material-icons.person:before{content:"\\e7fd"!important}' +
        '.scryerPageActive .pageTitle{display:none}' +
        '.scryerConnectCard{box-sizing:border-box;display:flex;flex-direction:column;align-items:center;justify-content:center;gap:1.35em;width:min(38em,calc(100% - 2em));min-height:24em;margin:3em auto;padding:2.5em 2em;border:1px solid rgba(255,255,255,.12);border-radius:1.1em;background:rgba(8,14,30,.78);box-shadow:0 1.2em 3em rgba(0,0,0,.35);text-align:center}' +
        '.scryerConnectBrands{display:flex;align-items:center;justify-content:center;gap:1.4em;width:100%}' +
        '.scryerConnectLogo{display:block;width:7.5em;height:7.5em;flex:0 0 7.5em}' +
        '.scryerConnectScryerLogo{object-fit:contain}' +
        '.scryerConnectJellyfinLogo{object-fit:contain}' +
        '.scryerConnectArrows{width:4.4em;height:2.8em;flex:0 1 4.4em;fill:none;stroke:#fff;stroke-width:4;stroke-linecap:round;stroke-linejoin:round;opacity:.88}' +
        '.scryerConnectMessage{max-width:30em;margin:0;font-size:1.15em;line-height:1.5}' +
        '.scryerConnectCard .scryerConnectionActions{width:min(22em,100%)}' +
        '.scryer-runtime-owned button.scryerConnectButton{box-sizing:border-box;width:100%;min-height:3.4em;border:0;border-radius:.55em;background:linear-gradient(100deg,#355baa,#de2189);color:#fff;font-size:1.15em;font-weight:700;letter-spacing:.02em;cursor:pointer}' +
        '.scryerConnectButton:hover{filter:brightness(1.12)}.scryerConnectButton:disabled{cursor:wait;filter:saturate(.45);opacity:.72}' +
        '@media(max-width:34em){.scryerConnectCard{min-height:20em;margin:1.5em auto;padding:2em 1.25em}.scryerConnectBrands{gap:.75em}.scryerConnectLogo{width:5.7em;height:5.7em;flex-basis:5.7em}.scryerConnectArrows{width:3.1em;flex-basis:3.1em}}' +
        '.scryerRequestTabs{display:flex;align-items:center;flex-wrap:wrap;gap:1.5em;margin:1em 0 1.2em;border-bottom:1px solid rgba(255,255,255,.1);padding-bottom:.8em}' +
        '.scryerTabGroup{display:flex;gap:1.2em}' +
        '.scryerDownloadTabs{margin:1em 0 1.2em;border-bottom:1px solid rgba(255,255,255,.1);padding-bottom:.8em}' +
        '.scryerTab{background:none;border:none;color:rgba(255,255,255,.6);font-weight:600;cursor:pointer;padding:.2em 0;border-bottom:2px solid transparent;display:flex;align-items:center;gap:.4em}' +
        '.scryerTab:hover{color:#fff}' +
        '.scryerTabActive{color:#fff;border-bottom-color:#00a4dc}' +
        '.scryerTabCount{background:rgba(255,255,255,.12);border-radius:1em;padding:.1em .6em;font-size:.8em;font-weight:700}' +
        '.scryerLibraryFilter{display:flex;align-items:center;gap:.6em;margin-left:auto}.scryerLibraryFilter .inputLabel{margin:0}' +
        '.scryerLibraryFilter.hide{display:none}' +
        '.scryerDownloadList{display:flex;flex-direction:column;gap:1em;margin-top:1em}' +
        '.scryerDownloadItem{padding:.9em 1em;border-radius:.5em;background:rgba(255,255,255,.05)}' +
        '.scryerDownloadHeader{display:flex;align-items:center;justify-content:space-between;gap:1em;margin-bottom:.5em}' +
        '.scryerDownloadTitle{font-weight:600}' +
        '.scryerDownloadState{font-size:.8em;text-transform:uppercase;letter-spacing:.03em;opacity:.75;white-space:nowrap}' +
        '.scryerDownloadState-COMPLETED,.scryerDownloadState-IMPORTED_SEEDING{color:#4caf50}' +
        '.scryerDownloadState-FAILED,.scryerDownloadState-IMPORT_FAILED,.scryerDownloadState-REMOVE_FAILED{color:#f44336}' +
        '.scryerDownloadState-WARNING{color:#e5a00d}' +
        '.scryerDownloadProgressTrack{height:.4em;border-radius:1em;background:rgba(255,255,255,.1);overflow:hidden}' +
        '.scryerDownloadProgressFill{height:100%;background:#00a4dc;transition:width .3s}' +
        '.scryerDownloadMeta{display:flex;gap:.8em;margin-top:.4em;font-size:.85em;opacity:.7}' +
        '.scryerDownloadAttention{margin-top:.5em;font-size:.85em;color:#e5a00d}' +
        '.scryerCalendarGrid{margin-top:1em;display:grid;grid-template-columns:repeat(auto-fill,minmax(11em,1fr));gap:1.2em}' +
        '.scryerCalendarCard{padding:.6em;border-radius:.5em;background:rgba(255,255,255,.05)}' +
        '.scryerCalendarPoster{margin-bottom:.5em}' +
        '.scryerCalendarPoster img,.scryerCalendarPoster .scryerPosterPlaceholder{width:100%;border-radius:4px;aspect-ratio:2/3;object-fit:cover;display:block}' +
        '.scryerCalendarCardDate{font-size:.75em;opacity:.6;text-transform:uppercase;letter-spacing:.03em}' +
        '.scryerCalendarCardTitle{font-weight:600;overflow:hidden;text-overflow:ellipsis;display:-webkit-box;-webkit-line-clamp:2;-webkit-box-orient:vertical}' +
        '.scryerCalendarCardEpisode{font-size:.85em;opacity:.7}' +
        '.scryerCalendarBadge{display:inline-block;margin-top:.3em;padding:.1em .6em;border-radius:1em;font-size:.75em;background:rgba(255,255,255,.1)}' +
        '.scryerCalendarBadge-AVAILABLE{color:#4caf50}' +
        '.scryerCalendarBadge-MISSING,.scryerCalendarBadge-SCAN_FAILED{color:#f44336}' +
        '.scryerCalendarBadge-UNMONITORED{color:#888}';

    if (!document.getElementById('scryer-style')) {
        var style = document.createElement('style');
        style.id = 'scryer-style';
        style.textContent = STYLE;
        document.head.appendChild(style);
    }
})();
