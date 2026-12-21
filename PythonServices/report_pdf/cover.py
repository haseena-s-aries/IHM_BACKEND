from reportlab.pdfbase import pdfmetrics

from report_pdf.helpers import (
    FONT_ARIAL,
    FONT_ARIAL_BOLD,
    FONT_TIMES,
    txt,
    format_date,
    draw_text,
    draw_centered_text,
    draw_image_in_box,
    draw_link_text,
)

from reportlab.lib import colors
from reportlab.lib.utils import ImageReader
from report_pdf.helpers import draw_link_text, resolve_file_path

# The company header box on the cover template: the "Client :" divider line
# is at x = 299 pt and the box bottom line at y = 99.5 pt.
CLIENT_DIVIDER_X = 299
LOGO_GAP_TO_DIVIDER = 6
LOGO_GAP_TO_TEXT = 8


def _trimmed_logo(image_path):
    """Logo image with its blank (transparent or white) margins removed, so
    the visible logo fills the space it is given. Returns (reader, w, h)."""
    file_path = resolve_file_path(image_path)
    if not file_path:
        return None
    try:
        from PIL import Image, ImageChops

        image = Image.open(file_path).convert("RGBA")
        alpha = image.getchannel("A").point(lambda a: 255 if a > 16 else 0)
        not_white = image.convert("L").point(lambda g: 255 if g < 245 else 0)
        box = ImageChops.multiply(alpha, not_white).getbbox()
        if box:
            image = image.crop(box)
        return ImageReader(image), image.width, image.height
    except Exception:
        reader = ImageReader(file_path)
        width, height = reader.getSize()
        return reader, width, height



def draw_company_block(c, report):
    block_left = 43
    block_right = 285
    block_top = 174
    # Allow the contact block to use the full header height above the table.
    block_bottom = 96

    # Keep the address column independent and move the logo away from it.
    # The wider box lets the logo grow without touching the page/client border.
    # Wider left column prevents the address and email lines from wrapping too
    # much, so the contact text can remain readable without being cut.
    # Keep the logo comfortably inside the company section, left of the
    # client divider, with a little lower placement.
    # Start the logo farther right to give the address/contact column more
    # horizontal room, while keeping the logo before the client divider.
    # Narrow the address column so long location lines wrap naturally, and
    # move the logo left with the reduced column width.
    logo_left = 180
    logo_right = 305
    logo_bottom = 103

    company_name = txt(report.get("companyName")).upper()
    company_address = txt(report.get("companyAddress"))
    company_tel = txt(report.get("companyTel"))
    company_fax = txt(report.get("companyFax"))
    company_website = txt(report.get("companyWebsite"))
    company_email = txt(report.get("companyEmail"))
    company_logo = report.get("companyLogoPath")

    def wrap_to_width(text, font, size, max_width):
        text = " ".join(txt(text).replace("\r", " ").replace("\n", " ").split())

        if not text:
            return []

        lines = []
        current = ""

        for word in text.split():
            candidate = f"{current} {word}".strip()

            if pdfmetrics.stringWidth(candidate, font, size) <= max_width:
                current = candidate
                continue

            if current:
                lines.append(current)
                current = ""

            # Handle a single word longer than the available width.
            part = ""

            for character in word:
                candidate_part = part + character

                if pdfmetrics.stringWidth(
                    candidate_part,
                    font,
                    size
                ) <= max_width:
                    part = candidate_part
                else:
                    if part:
                        lines.append(part)
                    part = character

            current = part

        if current:
            lines.append(current)

        return lines

    # Company name can use the complete width above the logo.
    name_size = 12
    name_width = block_right - block_left

    while name_size > 8:
        name_lines = wrap_to_width(
            company_name,
            FONT_ARIAL_BOLD,
            name_size,
            name_width
        )

        if len(name_lines) <= 2:
            break

        name_size -= 0.5

    name_lines = wrap_to_width(
        company_name,
        FONT_ARIAL_BOLD,
        name_size,
        name_width
    )[:2]

    current_y = block_top

    for line in name_lines:
        draw_text(
            c,
            block_left,
            current_y,
            line,
            font=FONT_ARIAL_BOLD,
            size=name_size
        )
        current_y -= name_size + 1

    current_y -= 2

    # Remaining information stays left of the logo. Lines wrap at this
    # width at most; the logo then starts right after the longest line.
    body_width = logo_left - block_left - 5
    available_height = current_y - block_bottom

    # Keep all wrapped address/contact lines visible inside the fixed header
    # height, including continuation lines such as 303-B and Doha, Qatar.
    body_size = 9

    def make_body_lines(size):
        rows = []

        for line in wrap_to_width(
            company_address,
            FONT_ARIAL,
            size,
            body_width
        ):
            rows.append(("text", line))

        for label, value in (
            ("Tel", company_tel),
            ("Fax", company_fax)
        ):
            if value:
                for line in wrap_to_width(
                    f"{label}: {value}",
                    FONT_ARIAL,
                    size,
                    body_width
                ):
                    rows.append(("text", line))

        if company_website:
            for line in wrap_to_width(
                company_website,
                FONT_ARIAL,
                size,
                body_width
            ):
                rows.append(("link", line))

        if company_email:
            email_lines = [
                email.strip()
                for email in company_email.replace("\r", "\n").split("\n")
                for email in email.split(",")
                if email.strip()
            ]

            for email in email_lines:
                for line in wrap_to_width(
                    email,
                    FONT_ARIAL,
                    size,
                    body_width
                ):
                    rows.append(("link", line))

        return rows

    def fit_text(width_limit):
        # Wrap the address/contact lines at width_limit and shrink the font
        # until they fit the header height.
        nonlocal body_width
        body_width = width_limit
        size = 9
        lines = make_body_lines(size)
        while size > 5 and len(lines) * (size + 1) > available_height:
            size -= 0.5
            lines = make_body_lines(size)
        right = block_left + max(
            (pdfmetrics.stringWidth(line, FONT_ARIAL, size) for _, line in lines),
            default=0,
        )
        return size, lines, right

    logo = _trimmed_logo(company_logo)
    logo_area_top = block_top - len(name_lines) * (name_size + 1) - 1
    logo_area_bottom = logo_bottom - 1
    logo_area_right = CLIENT_DIVIDER_X - LOGO_GAP_TO_DIVIDER

    def logo_size_for(text_right):
        if not logo:
            return 0
        _, image_w, image_h = logo
        area_w = max(logo_area_right - (text_right + LOGO_GAP_TO_TEXT), 1)
        area_h = max(logo_area_top - logo_area_bottom, 1)
        scale = min(area_w / image_w, area_h / image_h)
        return image_w * scale * image_h * scale

    # Default: text uses its normal width. For a wide logo, let the text wrap
    # a little narrower (never below 8 pt) when that makes the logo clearly
    # bigger, so wide logos are not drawn tiny.
    default_width = body_width
    body_size, body_lines, best_right = fit_text(default_width)
    best_area = logo_size_for(best_right)
    if logo:
        for width_limit in range(int(default_width) - 4, 79, -4):
            size, lines, right = fit_text(width_limit)
            if size < 8:
                break
            area = logo_size_for(right)
            if area > best_area * 1.1:
                body_size, body_lines, best_right, best_area = size, lines, right, area
    body_width = default_width

    line_height = body_size + 1

    for line_type, line in body_lines:
        if current_y - line_height < block_bottom:
            break

        if line_type == "link":
            draw_link_text(
                c,
                block_left,
                current_y,
                line,
                font=FONT_ARIAL,
                size=body_size
            )
        else:
            draw_text(
                c,
                block_left,
                current_y,
                line,
                font=FONT_ARIAL,
                size=body_size
            )

        current_y -= line_height

    # Logo: uses all the space right of the address/contact lines, below the
    # company name, and stays clear of the "Client :" divider. Blank margins
    # in the logo file are trimmed so the logo itself fills that space.
    if logo:
        reader, image_w, image_h = logo

        area_left = best_right + LOGO_GAP_TO_TEXT
        area_right = logo_area_right
        # Top: just under the company name; bottom: the header bottom line.
        area_top = logo_area_top
        area_bottom = logo_area_bottom

        area_w = max(area_right - area_left, 1)
        area_h = max(area_top - area_bottom, 1)
        scale = min(area_w / image_w, area_h / image_h)
        draw_w = image_w * scale
        draw_h = image_h * scale

        # Centre in the free area: no large gap on either side.
        draw_x = area_left + (area_w - draw_w) / 2
        draw_y = area_bottom + (area_h - draw_h) / 2

        c.drawImage(
            reader,
            draw_x,
            draw_y,
            draw_w,
            draw_h,
            preserveAspectRatio=True,
            mask="auto",
        )

def draw_cover_page(c, page_width, page_height, data):
    job = data.get("job") or {}
    vessel = data.get("vessel") or {}
    report = data.get("reportInfo") or {}

    # Vessel name: full page width 0 to 580, y=465, 24 size, centered.
    vessel_name = vessel.get("vesselName") or job.get("vesselName")
    vessel_text = f'"{txt(vessel_name).upper()}"' if txt(vessel_name) else ""

    if vessel_text:
        c.setFont("Times-Roman", 24)
        text_width = pdfmetrics.stringWidth(vessel_text, "Times-Roman", 24)
        x = (580 - text_width) / 2
        c.drawString(x, 465, vessel_text)

    # Company block.
    draw_company_block(c, report)

    # Client field: (350, 105, 540, 180)
    # If client logo exists, display logo. Otherwise display client name.
    client_logo = report.get("clientLogoPath")
    client_name = report.get("clientName") or job.get("clientName")

    has_logo = bool(txt(client_logo))
    has_name = bool(txt(client_name))

    if has_logo and has_name:
        draw_image_in_box(c, client_logo, 365, 125, 525, 178)

        draw_centered_text(
            c,
            350,
            105,
            540,
            125,
            txt(client_name).upper(),
            font=FONT_TIMES,
            size=10
        )

    elif has_logo:
        draw_image_in_box(c, client_logo, 350, 105, 540, 180)

    elif has_name:
        draw_centered_text(
            c,
            350,
            105,
            540,
            180,
            txt(client_name).upper(),
            font=FONT_TIMES,
            size=12
        )
    # Bottom table.
    draw_text(c, 135, 78, report.get("preparedBy"), font=FONT_TIMES, size=12)
    draw_text(c, 135, 50, report.get("checkedBy"), font=FONT_TIMES, size=12)
    draw_text(c, 135, 25, report.get("approvedBy"), font=FONT_TIMES, size=12)

    draw_text(c, 305, 78, report.get("uid"), font=FONT_TIMES, size=12)
    draw_text(c, 305, 50, job.get("jobNumber"), font=FONT_TIMES, size=12)
    draw_text(c, 305, 25, report.get("documentNo"), font=FONT_TIMES, size=12)

    # Date coordinate assumed as (500, 78, 550, 95)
    draw_centered_text(
        c,
        500,
        78,
        550,
        95,
        format_date(report.get("documentDate")),
        font=FONT_TIMES,
        size=12
    )

    draw_centered_text(
        c,
        500,
        20,
        550,
        40,
        report.get("revisionNo"),
        font=FONT_TIMES,
        size=12
    )


def draw_second_page(c, page_width, page_height, data):
    job = data.get("job") or {}
    vessel = data.get("vessel") or {}

    vessel_name = vessel.get("vesselName") or job.get("vesselName")
    imo_number = vessel.get("imoNumber") or job.get("imoNumber")

    vessel_text = f"VESSEL NAME : {txt(vessel_name).upper()}"
    imo_text = f"IMO NUMBER : {txt(imo_number).upper()}"

    c.setFont(FONT_TIMES, 18)

    vessel_text_width = pdfmetrics.stringWidth(vessel_text, FONT_TIMES, 18)
    vessel_x = (page_width - vessel_text_width) / 2
    c.drawString(vessel_x, 402, vessel_text)

    imo_text_width = pdfmetrics.stringWidth(imo_text, FONT_TIMES, 18)
    imo_x = (page_width - imo_text_width) / 2
    c.drawString(imo_x, 375, imo_text)


