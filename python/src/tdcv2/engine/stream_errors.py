"""What the streaming engines say when they cannot run a config."""

from __future__ import annotations


class UnsupportedError(RuntimeError):
    """A config this engine cannot answer row by row; the router picks another.

    The message is carried verbatim. A prefix added here would reach the user only because of
    which package they installed, and would land on refusals that already word themselves fully
    — which is how one refusal came to read four ways across the five implementations.
    """


def unsupported(feature: str, name: str) -> UnsupportedError:
    """The one refusal sentence, worded as the reference words it."""
    return UnsupportedError(
        f'stream mode: {feature} ("{name}") is not supported yet — '
        'use mode="disk" instead (the router then picks an engine that can), or remove it.'
    )


class StreamError(RuntimeError):
    """A config this engine understands and still cannot satisfy."""
