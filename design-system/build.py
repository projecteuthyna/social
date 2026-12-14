#!/usr/bin/env python3
"""Write tokens.css from tokens.json. Run it after changing tokens.json."""
import json
import pathlib

here = pathlib.Path(__file__).parent
tokens = json.loads((here / "tokens.json").read_text())


def block(selector, declarations, indent=""):
    lines = [f"{indent}{selector} {{"]
    lines += [f"{indent}  {name}: {value};" for name, value in declarations]
    lines.append(f"{indent}}}")
    return "\n".join(lines)


themes = [theme["id"] for theme in tokens["color"]["themes"]]
themed = tokens["color"]["tokens"] + tokens["shadow"]["tokens"]


def theme_values(theme):
    return [(f"--{t['name']}", t["value"][theme]) for t in themed]


out = [f"/* {tokens['name']}: generated from tokens.json by build.py. Do not edit. */"]

for font in tokens["type"]["fonts"]:
    declarations = [
        ("font-family", f"\"{font['family']}\""),
        ("src", f"url(\"{font['file']}\") format(\"woff2\")"),
        ("font-weight", font["weight"]),
        ("font-style", font["style"]),
        ("font-display", "swap"),
    ]
    if "unicodeRange" in font:
        declarations.append(("unicode-range", font["unicodeRange"]))
    out.append(block("@font-face", declarations))

first, *others = themes
out.append(block(f":root, [data-theme=\"{first}\"]", theme_values(first)))
for theme in others:
    out.append(
        f"@media (prefers-color-scheme: {theme}) {{\n"
        + block(":root:not([data-theme])", theme_values(theme), "  ")
        + "\n}"
    )
    out.append(block(f"[data-theme=\"{theme}\"]", theme_values(theme)))

plain = [
    (f"--{t['name']}", t["value"])
    for family in ("spacing", "radius", "size")
    for t in tokens[family]["tokens"]
]
plain += [(f"--font-{key}", stack) for key, stack in tokens["type"]["families"].items()]
out.append(block(":root", plain))

for group in tokens["type"]["groups"]:
    for style in group["styles"]:
        declarations = [
            ("font-family", f"var(--font-{style.get('family', group['family'])})"),
            ("font-size", style["fontSize"]),
            ("line-height", style["lineHeight"]),
            ("font-weight", style["fontWeight"]),
        ]
        if "letterSpacing" in style:
            declarations.append(("letter-spacing", style["letterSpacing"]))
        out.append(block(f".{style['name']}", declarations))

(here / "tokens.css").write_text("\n\n".join(out) + "\n")
