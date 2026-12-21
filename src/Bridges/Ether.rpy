# Ether - optional dialogue callback for Windows Ren'Py 8 games.
init 990 python in ether_bridge:
    import os
    from store import config, renpy
    def dialogue(event, what=None, **kwargs):
        if event != "begin" or not what or os.name != "nt":
            return
        try:
            text = renpy.filter_text_tags(what, allow=[]).strip()
            if 0 < len(text) <= 1200:
                with open(r"\\.\pipe\KotoLens.Dialogue.%d" % os.getpid(), "wb", buffering=0) as out:
                    out.write(text.encode("utf-8"))
        except (OSError, ValueError, TypeError):
            pass
    config.all_character_callbacks.append(dialogue)
