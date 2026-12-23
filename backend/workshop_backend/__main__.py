"""Run the Workshop backend: python -m workshop_backend"""

from __future__ import annotations

import logging

from aiohttp import web

from .config import Config
from .server import create_app


def main() -> None:
    logging.basicConfig(
        level=logging.INFO,
        format="%(asctime)s %(levelname)s %(name)s: %(message)s",
    )
    config = Config.from_env()
    app = create_app(config)
    logging.getLogger("workshop_backend").info(
        "Workshop backend listening on http://%s:%s (channel=%s, cache=%s)",
        config.host,
        config.port,
        config.channel,
        config.cache_dir,
    )
    if not config.configured:
        logging.getLogger("workshop_backend").warning(
            "Telegram credentials are not configured (missing %s). The API will serve cached "
            "data and generated placeholder thumbnails until the environment is configured.",
            ", ".join(config.missing_configuration()),
        )
    web.run_app(app, host=config.host, port=config.port, access_log=None)


if __name__ == "__main__":
    main()
