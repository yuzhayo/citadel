"""Read the public catalogue displayed by a live Comix browser page."""

import asyncio
import re
from urllib.parse import parse_qs, urlsplit

from providers import PyhostError

from .browser import _timeout_ms, _wait_for_application_page


TITLE_PATH = re.compile(r"/title/([a-z0-9]+)-[^/]+/?", re.I)
BROWSE_WRAP = ".list-wrap"
CHAPTERS_WRAP = ".mpage__chapters"

_RESULTS_READY = r"""selector => {
    const container = document.querySelector(selector);
    if (!container) return false;
    const links = selector === '.list-wrap' ? 'a[href^="/title/"]' : 'a.mchap-row__primary';
    return !!container.querySelector(links)
        || /\bno (results|titles|manga|chapters)\b/i.test(container.innerText);
}"""

_BROWSE_DATA = r"""selector => {
    const container = document.querySelector(selector);
    const items = new Map();
    for (const link of container.querySelectorAll('a[href^="/title/"]')) {
        const match = /^\/title\/([a-z0-9]+)-[^/]+\/?$/i.exec(link.pathname);
        const title = link.innerText.trim();
        if (!match || !title || items.has(match[1])) continue;
        let cover = null;
        let latest = null;
        for (let card = link.parentElement; card && card !== container; card = card.parentElement) {
            const poster = [...card.querySelectorAll('img')].find(img => img.closest('a')?.pathname === link.pathname);
            if (!poster) continue;
            cover = poster.getAttribute('src') ? poster.src : null;
            const chapter = /\bch\.\s*(\d+)(?![\d.])/i.exec(card.querySelector('.lrow__ch')?.innerText || '');
            if (chapter) latest = Number(chapter[1]);
            break;
        }
        items.set(match[1], {hid: match[1], title, url: link.href, poster: {medium: cover}, latestChapter: latest});
    }
    const nav = container.querySelector('nav[aria-label="Pagination"]');
    const current = Number(nav?.querySelector('[aria-current="page"]')?.textContent?.trim() || 1);
    const hasNext = [...(nav?.querySelectorAll('button') || [])].some(button => !button.disabled
        && (button.getAttribute('aria-label') === 'Next page' || Number(button.innerText.trim()) > current));
    return {items: [...items.values()], current, meta: {hasNext}};
}"""

_TITLE_DATA = r"""hid => {
    const data = JSON.parse(document.querySelector('#initial-data')?.textContent || '{}');
    const queries = data.queries || {};
    return {detail: queries[JSON.stringify(['manga','detail',hid])] || null,
        groups: queries[JSON.stringify(['manga','groups',hid])] || [],
        preferredGroup: document.querySelector('.mchap-row__group')?.innerText.trim() || null};
}"""

_CHAPTER_DATA = r"""arg => {
    const section = document.querySelector('.mpage__chapters');
    const nav = section.querySelector('nav[aria-label="Pagination"]');
    const current = Number(nav?.querySelector('[aria-current="page"]')?.textContent?.trim() || 1);
    const hasNext = [...(nav?.querySelectorAll('button') || [])].some(button => !button.disabled
        && (button.getAttribute('aria-label') === 'Next page' || Number(button.innerText.trim()) > current));
    const items = [];
    for (const row of section.querySelectorAll('.mchap-row')) {
        const link = row.querySelector('a.mchap-row__primary');
        if (!link || link.origin !== location.origin || !link.pathname.startsWith(arg.title + '/')) continue;
        const id = /\/(\d+)-chapter-[^/]+\/?$/.exec(link.pathname)?.[1];
        const number = /\bch\.\s*([\d.]+)/i.exec(row.querySelector('.mchap-row__ch')?.innerText || '')?.[1];
        if (id && number) items.push({id, number, groupId: arg.group, groupName: row.querySelector('.mchap-row__group')?.innerText.trim() || ''});
    }
    return {items, current, meta: {hasNext}, selectedGroup: section.querySelector('button.ubtn--soft')?.innerText.trim() || ''};
}"""


def _target(request):
    if not isinstance(request, dict):
        raise PyhostError("BAD_COMIX_CATALOG_PAGE", "Missing Comix catalogue request.")
    url, kind, number = request.get("url"), request.get("kind"), request.get("page")
    if not isinstance(url, str) or type(number) is not int or number < 1:
        raise PyhostError("BAD_COMIX_CATALOG_PAGE", "Invalid Comix catalogue page.")
    target = urlsplit(url)
    title = TITLE_PATH.fullmatch(target.path)
    if (target.scheme != "https" or target.netloc != "comix.ws"
            or (kind == "browse" and target.path != "/browse")
            or (kind in ("title", "chapters") and title is None)
            or kind not in ("browse", "title", "chapters")):
        raise PyhostError("BAD_COMIX_CATALOG_PAGE", "Comix catalogue navigation must stay on its public pages.")
    return target, kind, number, title.group(1) if title else None


async def _open(page, target, timeout):
    if page.url != target.geturl():
        response = await page.goto(target.geturl(), wait_until="domcontentloaded", timeout=timeout)
        if response is None or not response.ok:
            status = response.status if response is not None else "unknown"
            raise PyhostError("COMIX_CATALOG_HTTP", f"Comix catalogue returned HTTP {status}.")
    await _wait_for_application_page(page, timeout)
    actual = urlsplit(page.url)
    if actual.scheme != "https" or actual.netloc != "comix.ws" or actual.path.rstrip('/') != target.path.rstrip('/'):
        raise PyhostError("COMIX_CATALOG_REDIRECTED", "Comix did not leave the selected catalogue page open.")


async def _chapter_page(page, target, hid, number, timeout, session):
    group = parse_qs(target.query).get("group_id", [""])[0]
    if not re.fullmatch(r"[0-9]+", group):
        raise PyhostError("BAD_COMIX_CATALOG_PAGE", "Invalid Comix source group ID.")

    navigation = (target.path, group, number - 1)
    if number == 1:
        await _open(page, target, timeout)
    elif session.get("comix_catalog_chapters") != navigation:
        raise PyhostError("COMIX_CHAPTER_PAGE_CHANGED", "The Comix chapter page changed while reading the list. Reopen the title.")
    else:
        nav = page.locator(f'{CHAPTERS_WRAP} nav[aria-label="Pagination"]')
        before = await page.locator('.mchap-row__primary').first.get_attribute('href', timeout=timeout)
        next_page = nav.get_by_role('button', name=str(number), exact=True)
        if not await next_page.count():
            next_page = nav.get_by_role('button', name='Next page', exact=True)
        await next_page.press('Enter', timeout=timeout)
        await page.wait_for_function(r"""before => {
            const row = document.querySelector('.mchap-row__primary');
            return row && row.getAttribute('href') !== before;
        }""", arg=before, timeout=timeout)

    await page.wait_for_function(_RESULTS_READY, arg=CHAPTERS_WRAP, timeout=timeout)
    title = await page.evaluate(_TITLE_DATA, hid)
    group_data = next((item for item in title["groups"] if str(item.get("id")) == group), None)
    if group_data is None:
        raise PyhostError("COMIX_CHAPTER_GROUP_CHANGED", "Comix no longer lists the selected source group.")
    result = await page.evaluate(_CHAPTER_DATA, {"title": target.path.rstrip('/'), "group": group})
    if result['current'] != number:
        raise PyhostError("COMIX_CHAPTER_PAGE_CHANGED", "Comix did not display the requested chapter page.")
    if result['selectedGroup'] != group_data['name']:
        raise PyhostError("COMIX_CHAPTER_GROUP_CHANGED", "Comix did not display the selected source group.")
    session["comix_catalog_chapters"] = (target.path, group, number)
    result["detail"] = title["detail"]
    return result


async def read_page(host, message):
    target, kind, number, hid = _target(message.get("request"))
    session = host.get_session(message.get("session"))
    page = session.get("page")
    if page is None or page.is_closed():
        raise PyhostError("BROWSER_GONE", "The active Comix browser page is closed.")
    timeout = _timeout_ms(message, 40000)
    try:
        async with asyncio.timeout(timeout / 1000):
            if kind == "chapters":
                return await _chapter_page(page, target, hid, number, timeout, session)
            session.pop("comix_catalog_chapters", None)
            await _open(page, target, timeout)
            if kind == "title":
                title = await page.evaluate(_TITLE_DATA, hid)
                if title["detail"] is None:
                    raise PyhostError("COMIX_TITLE_NOT_FOUND", "Comix did not publish details for the selected title.")
                if title["detail"].get("hasChapters") is not False:
                    await page.wait_for_function(_RESULTS_READY, arg=CHAPTERS_WRAP, timeout=timeout)
                    title = await page.evaluate(_TITLE_DATA, hid)
                return title
            await page.wait_for_function(_RESULTS_READY, arg=BROWSE_WRAP, timeout=timeout)
            result = await page.evaluate(_BROWSE_DATA, BROWSE_WRAP)
            if result["current"] != number:
                raise PyhostError("COMIX_BROWSE_PAGE_CHANGED", "Comix did not display the requested Browse page.")
            return result
    except PyhostError:
        raise
    except Exception as error:
        if page.is_closed() or type(error).__name__ == "TargetClosedError":
            raise PyhostError("BROWSER_GONE", "The active Comix browser page closed.") from error
        raise PyhostError("COMIX_CATALOG_NOT_READY", f"Comix {kind} page did not become readable: {type(error).__name__}.") from error
