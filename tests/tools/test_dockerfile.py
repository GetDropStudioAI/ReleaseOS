"""REOS-223: lint the Dockerfile and .dockerignore offline; build the image only if a docker daemon answers. Run: python3 tests/tools/test_dockerfile.py
The build is skipped (and says so) without a daemon: a skipped build is not a pass."""
import re, subprocess, sys, unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "tools"))
import build_image  # noqa: E402

DF = (ROOT / "Dockerfile").read_text(encoding="utf-8")
LINES = [l.strip() for l in DF.splitlines() if l.strip() and not l.strip().startswith("#")]
IGN = [l.strip() for l in (ROOT / ".dockerignore").read_text(encoding="utf-8").splitlines() if l.strip() and not l.startswith("#")]


class DockerfileLint(unittest.TestCase):
    def test_stages_web_publish_runtime(self):
        stages = re.findall(r"^FROM\s+(\S+)\s+AS\s+(\w+)", DF, re.M)
        self.assertEqual([s for _, s in stages], ["web", "publish", "runtime"])
        imgs = dict((s, i) for i, s in stages)
        self.assertTrue(imgs["web"].startswith("node:22"))
        self.assertTrue(imgs["publish"].endswith("/sdk:10.0"))
        self.assertTrue(imgs["runtime"].endswith("/aspnet:10.0"))   # no SDK in what ships

    def test_web_build_goes_through_vite_into_wwwroot(self):
        self.assertIn("RUN npm run build", DF)
        self.assertIn("COPY --from=web /src/src/ReleaseMgmt.Api/wwwroot/", DF)

    def test_non_root_user_is_the_last_user(self):
        users = [l.split(None, 1)[1] for l in LINES if l.startswith("USER ")]
        self.assertTrue(users, "no USER instruction")
        self.assertNotIn(users[-1].split(":")[0], ("root", "0"))
        self.assertGreater(LINES.index(next(l for l in LINES if l.startswith("USER "))), LINES.index(next(l for l in LINES if l.startswith("COPY --from=publish"))))

    def test_healthcheck_hits_healthz_on_6080(self):
        hc = " ".join(l for l in LINES if "healthz" in l or l.startswith("HEALTHCHECK"))
        self.assertIn("HEALTHCHECK", DF); self.assertIn("/healthz", hc); self.assertIn("6080", hc)

    def test_ships_db_upgrades_and_schema(self):
        self.assertIn("COPY db/upgrades/ db/upgrades/", DF)   # runtime WORKDIR /app: <app>/db/upgrades is the verb's default
        self.assertIn("COPY db/schema.sql db/schema.sql", DF)
        self.assertRegex(DF, r"WORKDIR /app\n")
        self.assertIn("!db/upgrades/**", IGN)
        self.assertIn("!db/schema.sql", IGN)
        self.assertTrue(list((ROOT / "db" / "upgrades").glob("0*.sql")))

    def test_no_secret_baked_in(self):
        for l in LINES:
            if l.startswith(("ENV", "ARG")):
                self.assertNotRegex(l, r"(?i)(password|secret|token|apikey|connectionstring)\s*=\s*\S")
        for pat in ("**/*.pfx", "**/.env", "**/*.pem"):
            self.assertIn(pat, IGN)
        self.assertEqual(IGN[0], "**")   # deny by default

    def test_entrypoint_is_the_api_so_migrate_verb_is_reachable(self):
        self.assertIn('ENTRYPOINT ["dotnet", "ReleaseMgmt.Api.dll"]', DF)   # `docker run image migrate --expand-only`

    def test_copied_sources_exist(self):
        for l in LINES:
            m = re.match(r"COPY (?!--from)(.+?) (\S+)$", l)
            if m:
                for src in m.group(1).split():
                    self.assertTrue((ROOT / src.rstrip("/")).exists(), f"COPY source missing: {src}")


@unittest.skipUnless(build_image.docker_available(), "docker daemon not available: image NOT built")
class DockerBuild(unittest.TestCase):
    def test_image_builds(self):
        self.assertEqual(build_image.build("releasemgmt:test"), 0)


if __name__ == "__main__":
    if not build_image.docker_available():
        print("NOTE: no docker daemon: lint only, the image was not built", file=sys.stderr)
    unittest.main()
