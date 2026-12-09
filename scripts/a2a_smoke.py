#!/usr/bin/env python3
"""Talk to a running Agctor host with the independent a2a Python SDK.

Requires: pip install 'a2a-sdk==1.0.3'
Usage: python scripts/a2a_smoke.py http://127.0.0.1:5274
"""

import asyncio
import sys

import httpx
from a2a.client import A2ACardResolver, create_client
from a2a.types import a2a_pb2 as pb


async def main(base_url: str) -> None:
    async with httpx.AsyncClient() as http:
        card = await A2ACardResolver(http, base_url).get_agent_card()

    interface = card.supported_interfaces[0]
    print(f"card {card.name} {interface.protocol_binding} {interface.protocol_version} {interface.url}")
    print("skills", ", ".join(skill.id for skill in card.skills))
    if interface.protocol_version != "1.0" or interface.protocol_binding != "JSONRPC":
        raise SystemExit("agent card is not A2A JSON-RPC 1.0")

    client = await create_client(base_url)
    try:
        unknown = pb.Message(message_id="smoke-unknown", role=pb.ROLE_USER)
        unknown.parts.add(text="ping")
        unknown.metadata.fields["agctorSkillId"].string_value = "no-such-skill"
        try:
            async for _ in client.send_message(pb.SendMessageRequest(message=unknown)):
                pass
        except Exception as ex:
            print(f"unknown skill -> {type(ex).__name__}: {ex}")
            if "Unknown skill" not in str(ex):
                raise

        live = next((skill.id for skill in card.skills if skill.id != "no-such-skill"), None)
        if live:
            message = pb.Message(message_id="smoke-live", role=pb.ROLE_USER)
            message.parts.add(text="ping")
            message.metadata.fields["agctorSkillId"].string_value = live
            async with asyncio.timeout(15):
                async for event in client.send_message(pb.SendMessageRequest(message=message)):
                    print(event)
    finally:
        await client.close()


if __name__ == "__main__":
    asyncio.run(main(sys.argv[1] if len(sys.argv) > 1 else "http://127.0.0.1:5274"))
