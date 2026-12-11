"""Loopback-only Emby playback fixture. Serves known MP4 and HLS files and prints a request ledger."""
import argparse
import json
import re
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.parse import parse_qs, urlsplit


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("mp4", type=Path)
    parser.add_argument("hls", type=Path)
    parser.add_argument("--port", type=int, default=18983)
    args = parser.parse_args()
    mp4 = args.mp4.read_bytes()
    hls = {p.name: p.read_bytes() for p in args.hls.glob("segment-*.ts")}
    playlist = (args.hls / "media.m3u8").read_text(encoding="utf-8").splitlines()
    segments = [(playlist[i], playlist[i + 1]) for i in range(len(playlist) - 1)
                if playlist[i].startswith("#EXTINF:") and playlist[i + 1] in hls]
    if not mp4 or not segments:
        parser.error("Expected nonempty MP4 and generated HLS segments")

    class Handler(BaseHTTPRequestHandler):
        def log_message(self, *_):
            pass

        def reply(self, status, body=b"", kind="application/json", content_range=None):
            self.send_response(status)
            self.send_header("Content-Type", kind)
            self.send_header("Content-Length", str(len(body)))
            if content_range:
                self.send_header("Content-Range", content_range)
                self.send_header("ETag", '"fixture-v1"')
            self.end_headers()
            try:
                self.wfile.write(body)
            except (BrokenPipeError, ConnectionResetError, ConnectionAbortedError):
                pass  # VLC may abort a read on seek or stop.

        def do_DELETE(self):
            path = urlsplit(self.path).path
            print(f"DELETE {path}", flush=True)
            self.reply(204 if path == "/Videos/ActiveEncodings" else 404)

        def do_POST(self):
            path = urlsplit(self.path).path
            self.rfile.read(int(self.headers.get("Content-Length", "0")))
            print(f"POST {path}", flush=True)
            if path in ("/Items/direct/PlaybackInfo", "/Items/transcode/PlaybackInfo"):
                direct = path.startswith("/Items/direct/")
                source = {"Id": "source", "Container": "mp4", "RunTimeTicks": 450000000,
                          "SupportsDirectPlay": direct, "SupportsTranscoding": True,
                          "TranscodingUrl": "/hls/media.m3u8"}
                self.reply(200, json.dumps({"PlaySessionId": "fixture", "MediaSources": [source]}).encode())
            else:
                self.reply(204 if path.startswith("/Sessions/Playing") else 404)

        def do_GET(self):
            url = urlsplit(self.path)
            if url.path == "/Videos/direct/stream.mp4":
                header = self.headers.get("Range", "")
                match = re.fullmatch(r"bytes=(\d+)-(\d*)", header)
                if not match:
                    print("GET direct full", flush=True)
                    self.reply(200, mp4, "video/mp4")
                    return
                start = int(match[1])
                end = min(int(match[2]) if match[2] else len(mp4) - 1, len(mp4) - 1)
                if not 0 <= start <= end:
                    self.reply(416)
                    return
                print(f"GET direct range {start}-{end}", flush=True)
                self.reply(206, mp4[start:end + 1], "video/mp4", f"bytes {start}-{end}/{len(mp4)}")
            elif url.path == "/hls/media.m3u8":
                start = int(parse_qs(url.query).get("StartTimeTicks", ["0"])[0])
                index = min(start // 20_000_000, len(segments) - 1)
                print(f"GET HLS manifest StartTimeTicks={start}", flush=True)
                lines = ["#EXTM3U", "#EXT-X-VERSION:3", "#EXT-X-TARGETDURATION:2", "#EXT-X-MEDIA-SEQUENCE:0", "#EXT-X-PLAYLIST-TYPE:VOD"]
                for duration, name in segments[index:]:
                    lines.extend((duration, name))
                lines.append("#EXT-X-ENDLIST")
                self.reply(200, ("\n".join(lines) + "\n").encode(), "application/vnd.apple.mpegurl")
            elif url.path.startswith("/hls/") and url.path[5:] in hls:
                print(f"GET {url.path}", flush=True)
                self.reply(200, hls[url.path[5:]], "video/mp2t")
            elif url.path == "/Users/fixture-user":
                self.reply(200, b'{"Id":"fixture-user","Name":"Fixture"}')
            else:
                self.reply(404)

    with ThreadingHTTPServer(("127.0.0.1", args.port), Handler) as server:
        print(f"READY http://127.0.0.1:{server.server_port}", flush=True)
        server.serve_forever()


if __name__ == "__main__":
    main()
