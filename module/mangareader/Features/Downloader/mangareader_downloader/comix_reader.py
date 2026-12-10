"""Stage responses produced by Comix's own reader in a job-owned tab."""

import asyncio
import hashlib
import os
import re
from urllib.parse import urlsplit

from providers import PyhostError

from .browser import MAX_PAGE_BYTES, _contained_target, _require_http_url, _timeout_ms, _wait_for_application_page


READER_SLOTS = "main.rpage-main .rpage-page"
READER_PATH = re.compile(r"/title/[^/]+/[0-9]+-chapter-[^/]+")
IMAGE_HEADERS = ("x-scramble-seed", "x-scramble-grid", "x-scramble-algo", "x-scramble-hash")


def _chapter_location(url):
    parsed = urlsplit(_require_http_url(url, "url"))
    if parsed.scheme != "https" or parsed.netloc != "comix.ws" or not READER_PATH.fullmatch(parsed.path):
        raise PyhostError("BAD_CHAPTER_READER", "Invalid Comix reader location.")
    return parsed.path


async def read_manifest(host, message):
    """Resolve a stored chapter ID in a temporary tab of the active session."""
    session = host.get_session(message.get("session"))
    context = session.get("ctx")
    if context is None:
        raise PyhostError("CHAPTER_READER_CLOSED", "Comix browser is no longer open.")

    hid, chapter_id, number = (message.get(key) for key in ("title_hid", "chapter_id", "chapter_number"))
    for value, pattern in ((hid, r"[a-zA-Z0-9]+"), (chapter_id, r"[0-9]+"), (number, r"[0-9]+(?:\.[0-9]+)?")):
        if not isinstance(value, str) or not re.fullmatch(pattern, value):
            raise PyhostError("BAD_CHAPTER_READER", "The saved Comix job does not contain a valid chapter identity.")

    # Comix resolves this public ID-based address to its canonical reader link.
    # The title slug is not stored on older Queue jobs.
    url = f"https://comix.ws/title/{hid}-reader/{chapter_id}-chapter-{number}"
    timeout = _timeout_ms(message, 40000)
    page = None
    try:
        async with asyncio.timeout(timeout / 1000):
            page = await context.new_page()
            document = await page.goto(url, wait_until="domcontentloaded", timeout=timeout)
            if document is None or not document.ok:
                status = document.status if document is not None else "unknown"
                raise PyhostError("CHAPTER_READER_HTTP", f"Comix reader returned HTTP {status}.")
            await _wait_for_application_page(page, timeout)
            _chapter_location(page.url)
            slots = page.locator(READER_SLOTS)
            await slots.first.wait_for(state="attached", timeout=timeout)
            model = await page.evaluate(r"""() =>
                JSON.parse(document.querySelector('#initial-data')?.textContent || '{}').read || null
            """)
            title_id = message.get("title_id")
            if (not isinstance(model, dict) or model.get("mangaHid") != hid
                    or str(model.get("chapterId")) != chapter_id
                    or (isinstance(title_id, str) and title_id.isdecimal()
                        and str(model.get("mangaId")) != title_id)):
                raise PyhostError("BAD_CHAPTER_READER", "Comix opened a different chapter than the selected Queue job.")
            return {"url": page.url, "page_count": await slots.count()}
    except PyhostError:
        raise
    except Exception as error:
        if (page is not None and page.is_closed()) or type(error).__name__ == "TargetClosedError":
            raise PyhostError("CHAPTER_READER_CLOSED", "The Comix browser closed while reading the page list.") from error
        raise PyhostError("CHAPTER_READER_FAILED", "The Comix reader did not expose the selected chapter's page list.") from error
    finally:
        if page is not None and not page.is_closed():
            await page.close()


class _ReaderTab:
    def __init__(self, page, url, page_count):
        self.page = page
        self.url = url
        self.page_count = page_count
        self.responses = {}
        page.on("response", self.on_response)

    def on_response(self, response):
        if response.request.resource_type not in ("image", "fetch", "xhr") or 300 <= response.status < 400:
            return
        request = response.request
        while request is not None:
            self.responses[request.url] = response
            request = request.redirected_from

    async def start(self, timeout):
        document = await self.page.goto(self.url, wait_until="domcontentloaded", timeout=timeout)
        if document is None or not document.ok:
            status = document.status if document is not None else "unknown"
            raise PyhostError("CHAPTER_READER_HTTP", f"Comix reader returned HTTP {status}.")
        if _chapter_location(self.page.url) != _chapter_location(self.url):
            raise PyhostError("BAD_CHAPTER_READER", "Comix opened a different chapter.")
        await self.page.locator(READER_SLOTS).first.wait_for(state="attached", timeout=timeout)

    async def page_response(self, ordinal, image_url, timeout):
        slots = self.page.locator(READER_SLOTS)
        count = await slots.count()
        if count != self.page_count:
            raise PyhostError("CHAPTER_READER_ORDER", f"Comix reader shows {count} pages; expected {self.page_count}.")
        if image_url is None:
            await slots.nth(ordinal).scroll_into_view_if_needed(timeout=timeout)
            image = await self.page.wait_for_function(r"""([selector, index]) => {
                const slot = document.querySelectorAll(selector)[index];
                const image = slot?.querySelector('img');
                return image?.alt === `Page ${index + 1}` && image.complete && image.naturalWidth > 0
                    ? image.currentSrc : null;
            }""", arg=[READER_SLOTS, ordinal], timeout=timeout)
            response = self.responses.get(await image.json_value())
            if response is None:
                raise PyhostError("CHAPTER_READER_RESPONSE", "The browser has no image response for the selected reader page.")
            return response
        if image_url in self.responses:
            return self.responses[image_url]

        def matches(response):
            return self.responses.get(image_url) == response

        async with self.page.expect_response(matches, timeout=timeout) as pending:
            await slots.nth(ordinal).scroll_into_view_if_needed(timeout=timeout)
        return await pending.value


def _reader_key(message):
    key = message.get("reader")
    if not isinstance(key, str) or not re.fullmatch(r"[0-9a-f]{32}", key):
        raise PyhostError("BAD_CHAPTER_READER", "Invalid Comix reader job identity.")
    return key


async def save_page(host, message):
    session = host.get_session(message.get("session"))
    context = session.get("ctx")
    if context is None:
        raise PyhostError("CHAPTER_READER_CLOSED", "Comix browser is no longer open.")
    reader_id = _reader_key(message)
    url = _require_http_url(message.get("url"), "url")
    _chapter_location(url)
    image_url = message.get("page_url")
    if image_url is not None:
        image_url = _require_http_url(image_url, "page_url")
    ordinal = message.get("ordinal")
    count = message.get("page_count")
    if type(ordinal) is not int or type(count) is not int or not 0 <= ordinal < count:
        raise PyhostError("BAD_CHAPTER_READER", "Invalid Comix page ordinal or count.")
    target = _contained_target(message.get("path"), message.get("root"))
    timeout = _timeout_ms(message, 40000)
    readers = session.setdefault("comix_readers", {})
    reader = readers.get(reader_id)
    try:
        async with asyncio.timeout(timeout / 1000):
            if reader is None:
                reader = _ReaderTab(await context.new_page(), url, count)
                readers[reader_id] = reader
                await reader.start(timeout)
            if reader.url != url or reader.page_count != count:
                raise PyhostError("BAD_CHAPTER_READER", "Comix reader job chapter or count changed.")
            if reader.page.is_closed():
                raise PyhostError("CHAPTER_READER_CLOSED", "The Comix chapter tab closed.")
            response = await reader.page_response(ordinal, image_url, timeout)
            content_type = response.headers.get("content-type", "")
            evidence = {"status": response.status, "content_type": content_type}
            if not response.ok:
                return evidence
            size = response.headers.get("content-length", "")
            if size.isdecimal() and int(size) > MAX_PAGE_BYTES:
                raise PyhostError("PAGE_TOO_LARGE", "Comix reader image exceeds the page size limit.")
            body = await response.body()
            if len(body) > MAX_PAGE_BYTES:
                raise PyhostError("PAGE_TOO_LARGE", "Comix reader image exceeds the page size limit.")
            evidence.update({"path": target, "bytes": len(body), "sha256": hashlib.sha256(body).hexdigest(),
                             "response_headers": {name: response.headers[name]
                                                  for name in IMAGE_HEADERS if name in response.headers}})
            os.makedirs(os.path.dirname(target), exist_ok=True)
            temporary = target + ".part"
            try:
                with open(temporary, "wb") as output:
                    output.write(body)
                os.replace(temporary, target)
            finally:
                if os.path.exists(temporary):
                    os.unlink(temporary)
            return evidence
    except PyhostError:
        raise
    except Exception as error:
        if (reader is not None and reader.page.is_closed()) or type(error).__name__ == "TargetClosedError":
            raise PyhostError("CHAPTER_READER_CLOSED", "The Comix chapter tab or browser closed.") from error
        raise PyhostError("CHAPTER_READER_FAILED", f"Comix reader page {ordinal + 1}: {type(error).__name__}.") from error


async def close_reader(host, message):
    session = host.get_session(message.get("session"))
    reader = session.get("comix_readers", {}).pop(_reader_key(message), None)
    if reader is not None and not reader.page.is_closed():
        await reader.page.close()
    return {"closed": reader is not None}
