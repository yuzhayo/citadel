"""Browser proxy options are checked without launching a browser or account."""

import importlib
import sys
import types
import unittest
from pathlib import Path
from unittest.mock import Mock, patch

CLAIM = Path(__file__).resolve().parents[1] / "Features" / "Claim"
sys.path.insert(0, str(CLAIM))
lib = importlib.import_module("agentrouter_claim._lib")


class BrowserProxyOptionsTest(unittest.TestCase):
    def test_direct_omits_proxy(self):
        self.assertIsNone(lib.browser_proxy_options(None))

    def test_http_credentials_are_separate_and_decoded_once(self):
        self.assertEqual(
            {"server": "http://gateway.test:8080", "username": "User@zone",
             "password": "Pass:p%40"},
            lib.browser_proxy_options(
                "http://User%40zone:Pass%3Ap%2540@gateway.test:8080"))

    def test_unauthenticated_and_ipv6_routes(self):
        for address in ("http://gateway.test:8080", "https://[::1]:8443",
                        "socks5://gateway.test:1080"):
            with self.subTest(address=address):
                self.assertEqual({"server": address}, lib.browser_proxy_options(address))

    def test_bad_proxy_is_refused_without_echoing_it(self):
        for value in ("bad-private-value", "http://user:secret@host:0",
                      "ftp://user:secret@host:21"):
            with self.subTest():
                with self.assertRaises(ValueError) as error:
                    lib.browser_proxy_options(value)
                self.assertNotIn("secret", str(error.exception))
                self.assertNotIn("bad-private-value", str(error.exception))

    def test_claim_passes_the_options_to_the_actual_launch_boundary(self):
        flow = importlib.import_module("agentrouter_claim.flow")
        launch = Mock(side_effect=RuntimeError("stop at the launch boundary"))
        fake_api = types.ModuleType("camoufox.sync_api")
        fake_api.Camoufox = launch
        strategy = Mock()
        strategy.fail.return_value = 1
        with patch.dict(sys.modules, {"camoufox.sync_api": fake_api}), \
                patch.object(flow, "InlineStrategy", return_value=strategy), \
                patch.object(flow, "load_profile_json", return_value={}), \
                patch.object(flow, "free_lock"):
            flow.run_inline({"profileId": "test-only", "profileDir": "unused"},
                            proxy="http://User:Pass@gateway.test:8080")
        self.assertEqual(
            {"server": "http://gateway.test:8080", "username": "User", "password": "Pass"},
            launch.call_args.kwargs["proxy"])


if __name__ == "__main__":
    unittest.main()
