from reportlab.lib import colors
from reportlab.pdfbase import pdfmetrics

from report_pdf.helpers import (
    FONT_TIMES,
    txt,
    format_date,
    draw_text,
    split_text_to_lines,
)



def draw_wrapped_block(c, x, y, text, width, font=FONT_TIMES, size=12, leading=15, bold=False):
    value = txt(text)
    if not value:
        return y

    use_font = "Times-Bold" if bold else font
    lines = split_text_to_lines(value, use_font, size, width, max_lines=20)

    c.setFont(use_font, size)
    c.setFillColor(colors.black)

    for index, line in enumerate(lines):
        # Justify every line except the final line of the paragraph.
        words = line.split()
        if index < len(lines) - 1 and len(words) > 1:
            word_width = sum(pdfmetrics.stringWidth(word, use_font, size) for word in words)
            gap = (width - word_width) / (len(words) - 1)
            cursor_x = x
            for word_index, word in enumerate(words):
                c.drawString(cursor_x, y, word)
                cursor_x += pdfmetrics.stringWidth(word, use_font, size)
                if word_index < len(words) - 1:
                    cursor_x += gap
        else:
            c.drawString(x, y, line)
        y -= leading

    return y

def draw_introduction_page(c, page_width, page_height, data):
    report = data.get("reportInfo") or {}
    summary = data.get("ihmSummary") or {}
    sampling_count = summary.get("samplingCheckCount", 0)
    visual_count = summary.get("visualCheckCount", 0)

    # Replace the template body while leaving its common header/footer intact.
    c.saveState()
    c.setFillColor(colors.white)
    c.rect(60, 60, page_width - 120, page_height - 120, stroke=0, fill=1)
    c.restoreState()

    x = 73
    width = page_width - 146
    y = page_height - 80
    leading = 15

    draw_text(c, x, y, "1 INTRODUCTION", font="Times-Bold", size=12)
    y -= 25

    paragraphs = [
        "This Plan has been developed in accordance with the requirements of the IMO Guidelines for the Development of the Inventory of Hazardous Materials (Resolution MEPC.379(80), including the 2023 Revision and MEPC.405(83) amendments), the Hong Kong International Convention for the Safe and Environmentally Sound Recycling of Ships, 2009 (SR/CONF/45), and the EU Ship Recycling Regulation (EU) No. 1257/2013.",
        "The hazardous material survey involved the investigation and identification of hazardous materials listed in Table A and Table B of IMO Resolution MEPC.379(80), 2023 Revision & MEPC.405(83) or Annex I and Annex II of EMSA Guidance on IHM.",
        "The purpose of this plan is to reflect the inventory detailing the type, amount and location of hazardous materials used in the vessel construction and operations.",
        "This report is prepared for developing and providing safe working conditions for the vessel crew, protecting the marine environment.",
        "From the site survey and laboratory analysis results from an ISO 17025 accredited laboratory, a register of hazardous materials has been produced, in accordance with the requirements of The Guidelines for the Development of the Inventory of Hazardous Materials (MEPC.379(80), 2023 Revision and MEPC.405(83) amendments).",
    ]

    for paragraph in paragraphs:
        y = draw_wrapped_block(c, x, y, paragraph, width, size=12, leading=leading)
        y -= 10

    y = draw_wrapped_block(
        c, x, y,
        f"Total of {sampling_count} Nos. bulk samples were collected and {visual_count} Nos. were visually identified.",
        width, size=12, leading=leading
    ) - 10

    for value in (
        report.get("hazardousMaterialNoFindings"),
        report.get("hazardousMaterialFindings"),
    ):
        if txt(value):
            y = draw_wrapped_block(c, x, y, value, width, size=12, leading=leading, bold=True)
            y -= 10

    lab_report_no = txt(report.get("labReportNo"))
    if lab_report_no:
        draw_wrapped_block(
            c, x, y,
            f"Refer to attached Lab Test Report No: {lab_report_no}",
            width, size=12, leading=leading
        )

def draw_lab_report_reference_page(c, page_width, page_height, data):
    report = data.get("reportInfo") or {}

    draw_text(
        c,
        140,
        623,
        report.get("labReportNo"),
        font=FONT_TIMES,
        size=12
    )

    draw_text(
        c,
        155,
        600,
        format_date(report.get("labReportingDate")),
        font=FONT_TIMES,
        size=12
    )

