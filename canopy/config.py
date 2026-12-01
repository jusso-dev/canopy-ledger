import json
import os
import re
from pathlib import Path
from uuid import UUID


def settings():
    mode = os.getenv("CANOPY_MODE", "demo")
    if mode not in ("demo", "azure"):
        raise ValueError("CANOPY_MODE must be demo or azure")
    path = os.getenv("CANOPY_CONFIG")
    if mode == "azure" and not path:
        raise ValueError("Azure mode requires CANOPY_CONFIG")
    cfg = json.loads(Path(path or Path(__file__).with_name("demo.json")).read_text())
    cfg["mode"] = mode
    cfg["db"] = os.getenv("CANOPY_DB", f"instance/{mode}.sqlite")
    if not (cfg["subscriptions"] and cfg["operators"] and cfg["teams"]):
        raise ValueError("Configure subscriptions, operators and teams")
    for sub in cfg["subscriptions"]:
        UUID(sub)
    cfg["subscriptions"] = [s.lower() for s in cfg["subscriptions"]]
    keys = cfg["tag_keys"]
    if (
        set(keys) != {"owner", "classification", "criticality"}
        or len({v.lower() for v in keys.values()}) != 3
    ):
        raise ValueError("Configure three distinct governed tag keys")
    for key in [
        *keys.values(),
        *cfg["teams"],
        *cfg["classification"],
        *cfg["criticality"],
    ]:
        if not re.fullmatch(r"[A-Za-z0-9_.-]{1,128}", key):
            raise ValueError("Invalid taxonomy key")
    if (
        "unknown" in cfg["classification"]
        or "unknown" in cfg["criticality"]
        or not 1 <= cfg["review_days"] <= 730
    ):
        raise ValueError("Invalid review interval or reserved taxonomy value")
    if mode == "azure":
        UUID(cfg["tenant_id"])
        for person in cfg["operators"] + [
            p for t in cfg["teams"].values() for p in t["members"]
        ]:
            UUID(person)
    return cfg
