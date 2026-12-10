"""Entry pendaftaran plugin Downloader (MangaReader) untuk pyhost.

Pyhost memuat package ini sebagai plugin lewat ``CITADEL_PYHOST_PLUGINS`` dan
command ``downloader.*`` terdaftar melalui helper generik
``host.register_commands`` — core tidak mendapat branch fitur dan tidak tahu
arti command ini.

Plugin ini tidak memasang lifecycle hook: Downloader tidak memegang secret, dan
pembersihan browser sudah dijamin jalur ``_drop_session``/``close_all`` milik
core yang juga berjalan saat EOF dan shutdown.
"""

from mangareader_downloader import browser, comix_catalog, comix_reader

OWNER = "mangareader.downloader"

COMMANDS = {
    "downloader.open": browser.cmd_open,
    "downloader.api": browser.cmd_api,
    "downloader.fetch": browser.cmd_fetch,
    "downloader.render": browser.cmd_render,
    "downloader.comix.catalog_page": comix_catalog.read_page,
    "downloader.comix.reader_manifest": comix_reader.read_manifest,
    "downloader.comix.reader_page": comix_reader.save_page,
    "downloader.comix.reader_close": comix_reader.close_reader,
    "downloader.close": browser.cmd_close,
    "downloader.egress": browser.cmd_egress,
}


def install(host):
    """Daftarkan command pada host yang sedang hidup."""
    host.register_commands(OWNER, COMMANDS)
    return COMMANDS
