#!/usr/bin/env python3
from datetime import datetime, timezone
from pathlib import Path
import json


def main() -> int:
    now = datetime.now(timezone.utc).isoformat()
    output_path = Path("jobs") / "last_inference_run.json"
    output_path.parent.mkdir(parents=True, exist_ok=True)

    payload = {
        "status": "ok",
        "ran_at_utc": now,
        "message": "Dummy inference completed successfully.",
    }
    output_path.write_text(json.dumps(payload, indent=2), encoding="utf-8")
    print(json.dumps(payload))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
