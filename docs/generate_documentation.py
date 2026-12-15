from pathlib import Path
from datetime import date
import textwrap

import matplotlib.pyplot as plt
from matplotlib.patches import FancyBboxPatch, FancyArrowPatch
from matplotlib.lines import Line2D
from docx import Document
from docx.shared import Inches, Pt, RGBColor
from docx.enum.text import WD_ALIGN_PARAGRAPH
from docx.enum.section import WD_SECTION
from docx.enum.table import WD_TABLE_ALIGNMENT, WD_CELL_VERTICAL_ALIGNMENT
from docx.oxml import OxmlElement
from docx.oxml.ns import qn


ROOT = Path(__file__).resolve().parents[1]
OUT = ROOT / "docs"
DIAG = OUT / "diagramas_ascendra"
OUT.mkdir(exist_ok=True)
DIAG.mkdir(exist_ok=True)
DOCX = OUT / "Ascendra_Documentacion_Tecnica_y_Funcional.docx"

NAVY = "142B4A"
BLUE = "1465B8"
TEAL = "2C9D9A"
ORANGE = "D7843A"
LIGHT = "F2F6FA"
GRID = "C6D3DF"
INK = "1D2B3C"
MUTED = "5B6B7F"


def box(ax, x, y, w, h, text, fc="#F2F6FA", ec="#2C9D9A", fontsize=10,
        color="#142B4A", lw=1.6, radius=0.04, weight="normal"):
    p = FancyBboxPatch((x, y), w, h, boxstyle=f"round,pad=0.012,rounding_size={radius}",
                       linewidth=lw, edgecolor=ec, facecolor=fc)
    ax.add_patch(p)
    ax.text(x + w/2, y + h/2, text, ha="center", va="center", fontsize=fontsize,
            color=color, weight=weight, wrap=True)
    return p


def arrow(ax, x1, y1, x2, y2, color="#5B6B7F", label=None, rad=0.0):
    # Most diagram calls pass a short label as the fifth positional argument.
    # Hex values are reserved for explicit arrow colors.
    if isinstance(color, str) and not color.startswith("#"):
        if label is None:
            label = color
        color = "#5B6B7F"
    a = FancyArrowPatch((x1, y1), (x2, y2), arrowstyle="-|>", mutation_scale=12,
                        linewidth=1.3, color=color,
                        connectionstyle=f"arc3,rad={rad}")
    ax.add_patch(a)
    if label:
        ax.text((x1+x2)/2, (y1+y2)/2 + 0.03, label, fontsize=8, color=color,
                ha="center", va="center", bbox=dict(fc="white", ec="none", alpha=.75, pad=1))


def save_fig(name, draw, title):
    fig, ax = plt.subplots(figsize=(14, 7.5), dpi=180)
    ax.set_xlim(0, 1)
    ax.set_ylim(0, 1)
    ax.axis("off")
    fig.patch.set_facecolor("white")
    ax.set_facecolor("white")
    ax.text(0.02, 0.97, title, fontsize=17, weight="bold", color="#142B4A", va="top")
    draw(ax)
    path = DIAG / name
    fig.savefig(path, bbox_inches="tight", facecolor="white")
    plt.close(fig)
    return path


def draw_arch(ax):
    box(ax, .03, .38, .16, .26, "Navegador\nBlazor Interactive Server", fc="#EAF3FB", ec="#1465B8", weight="bold")
    box(ax, .26, .39, .19, .24, "Ascendra.Agents.Web\nRutas, UI, auth, exports", fc="#F0F7F7", ec="#2C9D9A", weight="bold")
    box(ax, .51, .54, .18, .19, "Application\nCasos de uso\ncontratos", fc="#FFF4E8", ec="#D7843A", weight="bold")
    box(ax, .51, .29, .18, .19, "Domain\nModelos y reglas\nAssignments / roles", fc="#FFF4E8", ec="#D7843A", weight="bold")
    box(ax, .75, .55, .20, .20, "Infrastructure\nPostgreSQL, migraciones,\nExcel, procesamiento", fc="#F0F7F7", ec="#2C9D9A", weight="bold")
    box(ax, .75, .25, .20, .18, "PostgreSQL\nFuente operativa\n+ auditoría", fc="#EAF3FB", ec="#1465B8", weight="bold")
    box(ax, .03, .09, .16, .15, "Excel / assets\nCarga controlada\nFondos y marca", fc="#FAF7F0", ec="#D7843A", weight="bold")
    box(ax, .51, .08, .18, .13, "Worker nocturno\nReconciliación 03:00\n(México)", fc="#F7F2FA", ec="#8563A8", weight="bold")
    arrow(ax, .19, .51, .26, .51, "HTTPS")
    arrow(ax, .45, .51, .51, .60, "servicios")
    arrow(ax, .45, .48, .51, .39, "reglas")
    arrow(ax, .69, .62, .75, .65, "repositorios")
    arrow(ax, .69, .38, .75, .34, "SQL")
    arrow(ax, .84, .55, .84, .43, "persistencia")
    arrow(ax, .19, .17, .75, .61, "importación / publicación", rad=-.12)
    arrow(ax, .60, .21, .84, .25, "procesamiento", rad=.05)


def draw_roles(ax):
    roles = [("Agente", .04, "#EAF3FB"), ("Supervisor", .22, "#EAF3FB"), ("Floor Support", .40, "#EAF3FB"), ("Gerente", .58, "#FFF4E8"), ("Director", .76, "#F7F2FA")]
    for name, x, fc in roles:
        box(ax, x, .73, .14, .13, name, fc=fc, ec="#1465B8", weight="bold")
    box(ax, .06, .39, .20, .16, "Operación personal\nPromesas · Seguimientos\nReferencias · Recursos", fc="#F0F7F7", ec="#2C9D9A")
    box(ax, .31, .39, .20, .16, "Supervisión\nCodificación · Monitoreo\nConsolas de equipo", fc="#F0F7F7", ec="#2C9D9A")
    box(ax, .56, .39, .20, .16, "Gestión\nCobranza · Proyección\nAnálisis · Directorio", fc="#FFF4E8", ec="#D7843A")
    box(ax, .81, .39, .13, .16, "Cargas\nUsuarios\nAsignación", fc="#F7F2FA", ec="#8563A8")
    box(ax, .08, .10, .84, .13, "Recursos / Script de cobranza · disponible para toda sesión autenticada", fc="#EAF3FB", ec="#1465B8", weight="bold")
    arrow(ax, .11, .73, .16, .55, rad=.10); arrow(ax, .29, .73, .20, .55, rad=-.10)
    arrow(ax, .47, .73, .40, .55, rad=-.10); arrow(ax, .65, .73, .66, .55)
    arrow(ax, .83, .73, .70, .55, rad=-.10)
    arrow(ax, .18, .39, .50, .23, rad=.15); arrow(ax, .41, .39, .50, .23)
    arrow(ax, .66, .39, .55, .23, rad=-.10); arrow(ax, .87, .39, .65, .23, rad=-.10)


def draw_data(ax):
    box(ax, .02, .73, .17, .14, "crm_agent_directory", fc="#EAF3FB", ec="#1465B8", weight="bold")
    box(ax, .02, .49, .17, .14, "credentials · sessions\nrest_days · history", fc="#F0F7F7", ec="#2C9D9A")
    box(ax, .02, .25, .17, .14, "assignment_accounts\nassignment_history", fc="#FFF4E8", ec="#D7843A")
    box(ax, .28, .73, .19, .14, "crm_import_lotes", fc="#FFF4E8", ec="#D7843A", weight="bold")
    box(ax, .28, .49, .19, .14, "crm_proceso_ejecuciones\ncrm_proceso_actual", fc="#F0F7F7", ec="#2C9D9A")
    box(ax, .28, .25, .19, .14, "vistas vigentes\ncartera · pagos · promesas", fc="#EAF3FB", ec="#1465B8")
    box(ax, .55, .73, .18, .14, "crm_proceso_cartera\ncrm_proceso_contactos", fc="#F0F7F7", ec="#2C9D9A")
    box(ax, .55, .49, .18, .14, "crm_proceso_pagos\ncrm_proceso_promesas", fc="#F0F7F7", ec="#2C9D9A")
    box(ax, .55, .25, .18, .14, "crm_clientes_operativos\ncrm_contactos_operativos", fc="#EAF3FB", ec="#1465B8")
    box(ax, .79, .73, .18, .14, "promesas\npromesas_historial", fc="#FFF4E8", ec="#D7843A")
    box(ax, .79, .49, .18, .14, "call_dispositions\nrecordatorios", fc="#F7F2FA", ec="#8563A8")
    box(ax, .79, .25, .18, .14, "chat_messages\nreferencias_manuales", fc="#F7F2FA", ec="#8563A8")
    arrow(ax, .105, .73, .105, .63); arrow(ax, .105, .49, .105, .39)
    arrow(ax, .375, .73, .375, .63); arrow(ax, .375, .49, .375, .39)
    arrow(ax, .47, .56, .55, .80); arrow(ax, .47, .56, .55, .56); arrow(ax, .47, .56, .55, .32)
    arrow(ax, .64, .73, .64, .63); arrow(ax, .64, .49, .64, .39)
    arrow(ax, .73, .80, .79, .80); arrow(ax, .73, .56, .79, .56); arrow(ax, .73, .32, .79, .32)


def draw_pipeline(ax):
    steps = [("1. Archivo\nExcel", .03, "#FAF7F0"), ("2. Lote\n+ SHA-256", .21, "#FFF4E8"), ("3. Tablas de\nproceso", .39, "#F0F7F7"), ("4. Cruces y\nreglas", .57, "#EAF3FB"), ("5. Vista\nvigente", .75, "#EAF3FB")]
    for txt, x, fc in steps:
        box(ax, x, .52, .14, .16, txt, fc=fc, ec="#1465B8", weight="bold")
    for i in range(4):
        arrow(ax, .17+i*.18, .60, .21+i*.18, .60, "")
    box(ax, .12, .20, .25, .13, "Auditoría: archivo, hoja,\nfilas, usuario, versión", fc="#F7F2FA", ec="#8563A8")
    box(ax, .44, .20, .25, .13, "Snapshots inmutables\n+ ejecución actual", fc="#F7F2FA", ec="#8563A8")
    box(ax, .76, .20, .15, .13, "UI / Excel\nfiltrado", fc="#F0F7F7", ec="#2C9D9A")
    arrow(ax, .28, .52, .28, .33, "", rad=.0); arrow(ax, .56, .52, .56, .33, ""); arrow(ax, .82, .52, .82, .33, "")


def draw_login(ax):
    box(ax, .03, .55, .14, .16, "Login\nusuario + contraseña", fc="#EAF3FB", ec="#1465B8", weight="bold")
    box(ax, .25, .66, .18, .14, "Directorio vigente\n+ hash scrypt", fc="#FFF4E8", ec="#D7843A")
    box(ax, .25, .42, .18, .14, "crm_agent_sessions\nuna sesión activa", fc="#F0F7F7", ec="#2C9D9A")
    box(ax, .51, .55, .18, .16, "Cookie ascendra_agentes\nclaims: id, rol, versión", fc="#EAF3FB", ec="#1465B8", weight="bold")
    box(ax, .76, .55, .18, .16, "UI con alcance\npersonal / equipo", fc="#F0F7F7", ec="#2C9D9A", weight="bold")
    box(ax, .51, .22, .18, .14, "Revalidación cada 15 s\nactividad + rol + sesión", fc="#F7F2FA", ec="#8563A8")
    arrow(ax, .17, .63, .25, .73, "valida"); arrow(ax, .17, .61, .25, .49, "registra")
    arrow(ax, .43, .73, .51, .63); arrow(ax, .43, .49, .51, .63)
    arrow(ax, .69, .63, .76, .63)
    arrow(ax, .60, .55, .60, .36, "cada 15 s")


def shade(cell, fill):
    tcPr = cell._tc.get_or_add_tcPr()
    shd = tcPr.find(qn("w:shd"))
    if shd is None:
        shd = OxmlElement("w:shd")
        tcPr.append(shd)
    shd.set(qn("w:fill"), fill)


def set_cell_border(cell, color=GRID, size="6"):
    tc = cell._tc
    tcPr = tc.get_or_add_tcPr()
    borders = tcPr.first_child_found_in("w:tcBorders")
    if borders is None:
        borders = OxmlElement("w:tcBorders")
        tcPr.append(borders)
    for edge in ("top", "left", "bottom", "right", "insideH", "insideV"):
        tag = "w:" + edge
        element = borders.find(qn(tag))
        if element is None:
            element = OxmlElement(tag)
            borders.append(element)
        element.set(qn("w:val"), "single")
        element.set(qn("w:sz"), size)
        element.set(qn("w:space"), "0")
        element.set(qn("w:color"), color)


def repeat_header(row):
    trPr = row._tr.get_or_add_trPr()
    tblHeader = OxmlElement("w:tblHeader")
    tblHeader.set(qn("w:val"), "true")
    trPr.append(tblHeader)


def set_cell(cell, text, bold=False, color=INK, size=8.5):
    cell.text = ""
    p = cell.paragraphs[0]
    p.paragraph_format.space_after = Pt(0)
    p.paragraph_format.space_before = Pt(0)
    p.alignment = WD_ALIGN_PARAGRAPH.LEFT
    r = p.add_run(str(text))
    r.bold = bold
    r.font.name = "Times New Roman"
    r.font.size = Pt(size)
    r.font.color.rgb = RGBColor.from_string(color)
    cell.vertical_alignment = WD_CELL_VERTICAL_ALIGNMENT.CENTER
    set_cell_border(cell)


def add_table(doc, headers, rows, widths=None, font_size=8.3):
    table = doc.add_table(rows=1, cols=len(headers))
    table.alignment = WD_TABLE_ALIGNMENT.CENTER
    table.style = "Table Grid"
    hdr = table.rows[0]
    repeat_header(hdr)
    for i, h in enumerate(headers):
        set_cell(hdr.cells[i], h, bold=True, color="FFFFFF", size=font_size)
        shade(hdr.cells[i], NAVY)
        if widths:
            hdr.cells[i].width = Inches(widths[i])
    for ridx, row in enumerate(rows):
        cells = table.add_row().cells
        for i, value in enumerate(row):
            set_cell(cells[i], value, size=font_size)
            shade(cells[i], "FFFFFF" if ridx % 2 == 0 else LIGHT)
            if widths:
                cells[i].width = Inches(widths[i])
    doc.add_paragraph().paragraph_format.space_after = Pt(2)
    return table


def add_bullets(doc, items, level=0):
    for item in items:
        p = doc.add_paragraph(style="List Bullet")
        p.paragraph_format.left_indent = Inches(0.25 + level * 0.2)
        p.paragraph_format.space_after = Pt(2)
        r = p.add_run(item)
        r.font.name = "Times New Roman"
        r.font.size = Pt(10)


def add_caption(doc, text):
    p = doc.add_paragraph()
    p.alignment = WD_ALIGN_PARAGRAPH.CENTER
    p.paragraph_format.space_before = Pt(2)
    p.paragraph_format.space_after = Pt(8)
    r = p.add_run(text)
    r.italic = True
    r.font.name = "Times New Roman"
    r.font.size = Pt(8.5)
    r.font.color.rgb = RGBColor.from_string(MUTED)


def add_figure(doc, path, caption, width=6.35):
    p = doc.add_paragraph()
    p.alignment = WD_ALIGN_PARAGRAPH.CENTER
    p.add_run().add_picture(str(path), width=Inches(width))
    add_caption(doc, caption)


def add_para(doc, text, bold_prefix=None):
    p = doc.add_paragraph()
    p.paragraph_format.space_after = Pt(6)
    p.paragraph_format.line_spacing = 1.08
    if bold_prefix and text.startswith(bold_prefix):
        r = p.add_run(bold_prefix)
        r.bold = True
        r.font.name = "Times New Roman"
        r.font.size = Pt(10.5)
        r2 = p.add_run(text[len(bold_prefix):])
        r2.font.name = "Times New Roman"
        r2.font.size = Pt(10.5)
    else:
        r = p.add_run(text)
        r.font.name = "Times New Roman"
        r.font.size = Pt(10.5)
    return p


def add_heading(doc, text, level=1):
    p = doc.add_heading(text, level=level)
    for r in p.runs:
        r.font.name = "Times New Roman"
        r.font.color.rgb = RGBColor.from_string(NAVY if level == 1 else BLUE)
    return p


def add_page_number(paragraph):
    run = paragraph.add_run()
    fldChar1 = OxmlElement("w:fldChar")
    fldChar1.set(qn("w:fldCharType"), "begin")
    instrText = OxmlElement("w:instrText")
    instrText.set(qn("xml:space"), "preserve")
    instrText.text = " PAGE "
    fldChar2 = OxmlElement("w:fldChar")
    fldChar2.set(qn("w:fldCharType"), "end")
    run._r.append(fldChar1)
    run._r.append(instrText)
    run._r.append(fldChar2)


def make_doc():
    paths = [
        save_fig("arquitectura.png", draw_arch, "Arquitectura lógica de Ascendra"),
        save_fig("relaciones_funcionalidades.png", draw_roles, "Relación entre roles y funcionalidades"),
        save_fig("modelo_datos.png", draw_data, "Modelo de datos operativo y de soporte"),
        save_fig("flujo_datos.png", draw_pipeline, "Flujo de importación, procesamiento y publicación"),
        save_fig("flujo_login_operacion.png", draw_login, "Flujo de autenticación y alcance de sesión"),
    ]

    doc = Document()
    sec = doc.sections[0]
    sec.top_margin = Inches(.7); sec.bottom_margin = Inches(.7)
    sec.left_margin = Inches(.78); sec.right_margin = Inches(.78)
    sec.page_width = Inches(8.5); sec.page_height = Inches(11)
    styles = doc.styles
    styles["Normal"].font.name = "Times New Roman"
    styles["Normal"].font.size = Pt(10.5)
    styles["Title"].font.name = "Times New Roman"
    styles["Title"].font.size = Pt(27)
    styles["Title"].font.bold = True
    for name, size, color in [("Heading 1", 17, NAVY), ("Heading 2", 13, BLUE), ("Heading 3", 11, TEAL)]:
        styles[name].font.name = "Times New Roman"; styles[name].font.size = Pt(size); styles[name].font.bold = True; styles[name].font.color.rgb = RGBColor.from_string(color)
    # Header / footer
    header = sec.header.paragraphs[0]
    header.text = "ASCENDRA  |  DOCUMENTACIÓN TÉCNICA Y FUNCIONAL"
    header.alignment = WD_ALIGN_PARAGRAPH.RIGHT
    for r in header.runs:
        r.font.name = "Times New Roman"; r.font.size = Pt(8); r.font.color.rgb = RGBColor.from_string(MUTED)
    footer = sec.footer.paragraphs[0]
    footer.alignment = WD_ALIGN_PARAGRAPH.CENTER
    rr = footer.add_run("Documento interno · Código 134d250 · Página ")
    rr.font.name = "Times New Roman"; rr.font.size = Pt(8); rr.font.color.rgb = RGBColor.from_string(MUTED)
    add_page_number(footer)
    doc.core_properties.title = "Ascendra — Documentación técnica y funcional"
    doc.core_properties.subject = "Arquitectura, operación, datos y seguridad"
    doc.core_properties.author = "Ascendra"
    doc.core_properties.comments = "Documento interno de referencia"

    # Cover
    p = doc.add_paragraph(); p.space_after = Pt(8)
    p.alignment = WD_ALIGN_PARAGRAPH.CENTER
    r = p.add_run("ASCENDRA")
    r.font.name = "Times New Roman"; r.font.size = Pt(18); r.font.bold = True; r.font.color.rgb = RGBColor.from_string(BLUE)
    p = doc.add_paragraph(style="Title"); p.alignment = WD_ALIGN_PARAGRAPH.CENTER
    p.add_run("Documentación técnica y funcional")
    p = doc.add_paragraph(); p.alignment = WD_ALIGN_PARAGRAPH.CENTER
    r = p.add_run("CRM de cobranza, asignación y seguimiento operativo")
    r.font.name = "Times New Roman"; r.font.size = Pt(14); r.font.color.rgb = RGBColor.from_string(MUTED)
    doc.add_paragraph("\n")
    add_table(doc, ["Control", "Valor"], [
        ("Versión documentada", "Código 134d250 · rama main"),
        ("Fecha de corte", "14 de diciembre de 2026"),
        ("Repositorio", "Ascendra.AgentsNetCore"),
        ("Tecnología principal", "ASP.NET Core 10 · Blazor Interactive Server · PostgreSQL"),
        ("Clasificación", "Documento interno para operación, dirección y mantenimiento"),
    ], widths=[1.7, 4.7], font_size=9)
    doc.add_paragraph("\n")
    p = doc.add_paragraph(); p.alignment = WD_ALIGN_PARAGRAPH.CENTER
    r = p.add_run("Este documento describe el comportamiento implementado en el código y la configuración revisados. No incluye credenciales, datos personales de clientes ni secretos de despliegue.")
    r.font.name = "Times New Roman"; r.font.size = Pt(10); r.italic = True; r.font.color.rgb = RGBColor.from_string(MUTED)
    doc.add_page_break()

    add_heading(doc, "1. Resumen ejecutivo", 1)
    add_para(doc, "Ascendra es una aplicación web de operación de cobranza. Centraliza el padrón de agentes, la carga de cartera y pagos, la asignación de cuentas, el registro de promesas, el seguimiento de contactos, la consulta de referencias y los indicadores de recuperación. La aplicación mantiene una separación clara entre la interfaz y el procesamiento: los archivos Excel son una vía de entrada controlada, mientras que PostgreSQL conserva el estado operativo, la trazabilidad de importaciones y el historial de cambios.")
    add_para(doc, "La solución se ejecuta como un servicio ASP.NET Core en contenedor. La interfaz usa Blazor Interactive Server; la autenticación se basa en cookie y sesiones persistidas; el procesamiento opera sobre snapshots versionados para que los paneles y las exportaciones consulten una misma fotografía operativa. Los cambios sensibles se realizan mediante servicios transaccionales y vuelven a validar permisos antes de escribir.")
    add_table(doc, ["Capacidad", "Resultado operativo"], [
        ("Gestión de usuarios", "Directorio, roles, credenciales, días de descanso, historial y control de versión."),
        ("Cargas", "Importación de cartera, pagos, contactos, referencias y catálogos; publicación con auditoría."),
        ("Asignación", "Distribución completa, recálculo conservador y mezcla total de cuentas activas."),
        ("Cobranza", "Matriz diaria, comparativo semanal, detalle de pagos y exportación Excel."),
        ("Promesas", "Registro, seguimiento, conciliación, agenda y cumplimiento."),
        ("Supervisión", "Codificación, monitoreo, consolas de equipo, chat y métricas."),
        ("Recursos", "Script de cobranza por secciones, visible para cualquier sesión autenticada."),
    ], widths=[1.55, 4.85])

    add_heading(doc, "2. Alcance y fuentes revisadas", 1)
    add_para(doc, "La documentación se construyó a partir de la estructura del repositorio, las páginas Razor, los servicios de aplicación, los modelos de dominio, las migraciones PostgreSQL, la configuración de ejecución, el Dockerfile, el manifiesto de Render y la estrategia de pruebas. Se trata de una descripción del sistema implementado, no de una propuesta de arquitectura futura.")
    add_table(doc, ["Fuente", "Uso en la documentación"], [
        ("README.md", "Propósito, instalación, operación diaria, PostgreSQL, Render y reglas de carga."),
        ("src/Ascendra.Agents.Web", "Rutas, autorización, UI, sesión, exportaciones y composición de servicios."),
        ("src/Ascendra.Agents.Domain", "Roles, permisos, modelos, reglas de asignación y dominio operativo."),
        ("src/Ascendra.Agents.Application", "Casos de uso y contratos de repositorio."),
        ("src/Ascendra.Agents.Infrastructure", "Esquema SQL, migraciones, importadores, procesamiento y persistencia."),
        ("tests/Ascendra.Agents.Tests", "Reglas e integraciones verificables, incluidos escenarios PostgreSQL."),
        ("Dockerfile / render.yaml", "Construcción, publicación, health check y variables de entorno."),
    ], widths=[2.1, 4.3])

    add_heading(doc, "3. Arquitectura de solución", 1)
    add_para(doc, "La solución está organizada por responsabilidades. Web contiene la experiencia de usuario, las rutas y la seguridad; Application coordina casos de uso; Domain concentra reglas y modelos; Infrastructure encapsula PostgreSQL, Excel, migraciones y procesamiento. Esta separación permite cambiar la forma de presentar o importar información sin duplicar las reglas de negocio.")
    add_figure(doc, paths[0], "Figura 1. Capas principales y dependencias de ejecución.")
    add_table(doc, ["Capa", "Responsabilidades", "Ejemplos"], [
        ("Web", "Rutas, componentes, autorización, estado de sesión, exportaciones y recursos estáticos.", "Collection.razor, MainLayout.razor, Program.cs"),
        ("Application", "Orquestación de casos de uso y contratos para acceso a datos.", "Servicios de promesas, cargas, referencias y consultas"),
        ("Domain", "Entidades, roles, permisos y reglas deterministas.", "Agents.cs, Assignments.cs, OperationalPermissions.cs"),
        ("Infrastructure", "PostgreSQL, migraciones, lectores Excel, snapshots y workers.", "PostgresDatabase.cs, DatabaseMigrations.cs"),
        ("Datos externos", "Archivos de entrada y assets de marca; no son la fuente final de consulta.", "data/input, assets"),
    ], widths=[1.0, 3.0, 2.4])

    add_heading(doc, "4. Mapa funcional y navegación", 1)
    add_para(doc, "La navegación se adapta al rol. La interfaz mantiene un núcleo personal para todos los usuarios autenticados y agrega consolas de equipo o gestión cuando el rol lo permite. Recursos es transversal: contiene el script de cobranza y se encuentra disponible para toda sesión autenticada.")
    add_figure(doc, paths[1], "Figura 2. Relación entre roles y grupos funcionales.")
    add_table(doc, ["Ruta", "Acceso", "Función"], [
        ("/", "Cualquier usuario autenticado", "Inicio personal o de equipo según rol."),
        ("/recursos", "Cualquier usuario autenticado", "Script de cobranza: seis secciones y speech de cada sección."),
        ("/registrar-promesa", "Cualquier usuario autenticado", "Captura y actualización de promesas."),
        ("/seguimientos", "Cualquier usuario autenticado", "Agenda y recordatorios propios."),
        ("/referencias", "Cualquier usuario autenticado", "Búsqueda de clientes, referencias y contactos manuales."),
        ("/whatsapp", "Cualquier usuario autenticado", "Búsqueda telefónica y previsualización de mensaje."),
        ("/asignacion", "Agente", "Consulta de asignación y exportación personal."),
        ("/codificacion", "Gerente, Supervisor, Floor Support", "Tipificaciones, resultados y monitoreo de llamadas."),
        ("/monitoreo", "Gerente, Supervisor, Floor Support", "Indicadores operativos de equipo."),
        ("/equipo/*", "Gerente, Supervisor, Floor Support, Director", "Chat, promesas y pagos de equipo."),
        ("/cobranza", "Gerente", "Matriz diaria, comparativo semanal y detalle de pagos."),
        ("/analisis", "Gerente", "Dashboards y exploración de indicadores."),
        ("/proyeccion", "Gerente", "Proyección diaria y validación histórica."),
        ("/cargas", "Gerente, Director", "Archivos, recálculo, mezcla y distribución."),
        ("/usuarios", "Gerente, Director", "Directorio, credenciales y días de descanso."),
    ], widths=[1.2, 2.1, 3.1], font_size=7.8)

    add_heading(doc, "5. Identidad, seguridad y permisos", 1)
    add_para(doc, "La autenticación consulta el directorio vigente, valida la contraseña almacenada como hash scrypt y crea una sesión persistida en crm_agent_sessions. La cookie ascendra_agentes contiene identificadores y rol; cada solicitud se revalida contra el directorio y la sesión, con una ventana de comprobación de 15 segundos. La sesión anterior del mismo usuario se sustituye al iniciar una nueva.")
    add_figure(doc, paths[4], "Figura 3. Autenticación, sesión persistida y alcance de interfaz.")
    add_table(doc, ["Rol", "Alcance principal", "Permisos sensibles"], [
        ("Agente", "Cartera, promesas, seguimientos, referencias, WhatsApp, asignación propia y recursos.", "No administra directorio ni ve consolas de equipo."),
        ("Supervisor", "Operación personal + monitoreo, codificación y consolas de equipo.", "Puede gestionar promesas según permiso operativo."),
        ("Floor Support", "Supervisión operativa, monitoreo, codificación y consolas de equipo.", "Sin administración de directorio."),
        ("Gerente", "Acceso completo a gestión, análisis, cobranza, proyección, cargas y equipo.", "Gestiona directorio, promesas, asignaciones y cargas."),
        ("Director", "Consola de equipo y administración de directorio/cargas.", "No se marca como acceso completo de operación personal en el modelo."),
    ], widths=[1.0, 3.35, 2.05])
    add_bullets(doc, [
        "Cookie HttpOnly, SameSite=Lax y expiración deslizante de dos horas.",
        "Rate limiter de login: ocho solicitudes por ventana de diez minutos por IP de origen.",
        "Las páginas llevan [Authorize] y las operaciones de escritura vuelven a validar permisos dentro del servicio.",
        "Los cambios editables o eliminables conservan historial con usuario, fecha, acción y valores anterior/nuevo.",
        "La vista local de demostración está deshabilitada en producción (Security:AllowLocalPreview=false).",
    ])

    add_heading(doc, "6. Modelo de datos y cruces", 1)
    add_para(doc, "El modelo combina un directorio de identidad, lotes de importación, ejecuciones de procesamiento, tablas de estado vigente y entidades de soporte operativo. Las tablas de proceso se vinculan por id_ejecucion; crm_proceso_actual indica cuál ejecución se expone a las vistas vigentes. De este modo, la interfaz no mezcla filas de cargas distintas.")
    add_figure(doc, paths[2], "Figura 4. Relaciones principales del modelo de datos.")
    add_table(doc, ["Grupo", "Tablas / vistas", "Cruce clave"], [
        ("Identidad", "crm_agent_directory, credentials, sessions, rest_days", "agent_id; username único activo; historial por entidad."),
        ("Importación", "crm_import_lotes, crm_assignment_loads", "sha256/source_fingerprint + conjunto/kind."),
        ("Procesamiento", "crm_proceso_ejecuciones, crm_proceso_actual", "id_ejecucion y huella de fuentes."),
        ("Cartera y contactos", "crm_proceso_cartera, crm_proceso_contactos, clientes/contactos_operativos", "cliente_unico; FK a ejecución; teléfonos JSONB en cartera."),
        ("Pagos y promesas", "crm_proceso_pagos, crm_proceso_promesas, promesas, promesas_historial", "cliente_unico, agente_id, id_promesa y fecha."),
        ("Asignación", "crm_assignment_accounts, crm_assignment_history", "cliente_unico, agente_id, estrato y ancla de promesa."),
        ("Interacción", "call_dispositions, recordatorios, chat_messages, referencias_manuales", "agent/client/phone; índices por tiempo y estado."),
    ], widths=[1.25, 2.6, 2.55])
    add_heading(doc, "6.1 Cruces operativos", 2)
    add_table(doc, ["Cruce", "Origen", "Destino", "Uso"], [
        ("Pagos → agente", "crm_proceso_pagos.agente_id", "Directorio canónico", "Matriz diaria, ranking y comparativo semanal."),
        ("Pago → promesa", "id_promesa_asignada / id_promesa_base", "crm_proceso_promesas / promesas", "Cumplimiento y conciliación."),
        ("Cliente → cartera", "cliente_unico", "crm_proceso_cartera", "Saldo, producto, estatus y cartera vigente."),
        ("Cliente → contactos", "cliente_unico", "crm_proceso_contactos + contactos operativos", "Referencia, parentesco y teléfono."),
        ("Cliente → tipificación", "client_id", "call_dispositions", "Historial de contacto y resultado."),
        ("Cuenta → agente", "crm_assignment_accounts.agente_id", "crm_agent_directory", "Asignación actual, goteo y anclas."),
    ], widths=[1.3, 2.0, 2.0, 1.1], font_size=7.8)

    add_heading(doc, "7. Ingesta, procesamiento y publicación", 1)
    add_para(doc, "El archivo Excel no se consulta directamente desde las pantallas. Primero se valida, se identifica mediante huella SHA-256 y se registra como lote. El procesamiento crea una ejecución de snapshot, aplica reglas de normalización y genera vistas vigentes. Los paneles, las exportaciones y los cruces de pagos consultan esa ejecución actual.")
    add_figure(doc, paths[3], "Figura 5. Cadena de control desde el archivo hasta la pantalla.")
    add_table(doc, ["Entrada", "Hoja / regla", "Resultado"], [
        ("Cartera", "CARTERA; claves CLIENTE_UNICO, NOMBRE_CTE, DIQUE, PRODUCTO, SALDO_TOTAL", "Cartera operativa y asignación."),
        ("Pagos", "Segmento; requiere Año; semana derivada a ISO", "Pagos con anio, semana, semana_archivo, anio_iso y semana_iso."),
        ("Referencias", "Dashboard", "Contactos de referencia y búsqueda de cliente."),
        ("Headcount", "id, nombre, apellidos, usuario, estado y rol", "Directorio vigente de agentes."),
        ("Asignación", "Columnas de cuenta; no admite duplicados", "Carga completa/goteo y distribución."),
    ], widths=[1.2, 3.3, 2.1])
    add_bullets(doc, [
        "Cada lote conserva archivo, hoja, usuario, número de filas, columnas, huella y versión del lector.",
        "La operación correcta es cargar desde Cargas; no se recomienda escribir directamente en tablas de producción.",
        "Las promesas nuevas se reflejan de inmediato; los cruces se reconcilian en la siguiente importación y en la rutina nocturna de las 03:00, zona horaria de Ciudad de México.",
        "Las ejecuciones de procesamiento y el snapshot actual permiten repetir lecturas sin mezclar fuentes históricas.",
    ])

    add_heading(doc, "8. Flujos de negocio", 1)
    add_heading(doc, "8.1 Asignación de cartera", 2)
    add_para(doc, "El dominio distingue tres operaciones. Publicar carga la cartera y construye la distribución inicial; Recalcular conserva las asignaciones de agentes activos, retira bajas y balancea cuentas para agentes nuevos; Mezclar redistribuye completamente las cuentas activas. Las cuentas ancladas por promesa se identifican para evitar romper el vínculo operativo.")
    add_heading(doc, "8.2 Cobranza y comparativos", 2)
    add_para(doc, "La matriz diaria agrupa pagos por agente y día de la semana ISO, muestra lunes a domingo y total, y permite abrir el detalle de pagos de una celda. El comparativo semanal agrega los pagos por agente y por las semanas seleccionadas. Ambas vistas respetan el alcance del usuario y pueden exportar el resultado filtrado a Excel.")
    add_heading(doc, "8.3 Promesas y seguimiento", 2)
    add_para(doc, "El registro de promesa valida el cliente, el agente, la fecha y el monto; la entidad conserva estado, origen y referencia externa. La agenda de seguimientos usa recordatorios con fecha programada, notificación y cancelación. El servicio bloquea promesas activas incompatibles y registra la conciliación cuando llegan pagos.")
    add_heading(doc, "8.4 Recursos", 2)
    add_para(doc, "La sección Recursos presenta el Script de cobranza Banco Azteca (Titular) en seis tarjetas navegables: apertura y control, sondeo, labor educacional, manejo de objeciones, consecuencias de no pago y cierre. El contenido es de consulta y no altera cartera, promesas ni asignaciones.")

    add_heading(doc, "9. Consultas, alcance y exportaciones", 1)
    add_para(doc, "DashboardQueries calcula el alcance antes de aplicar los filtros. Para una vista personal usa primero el identificador del agente y, como respaldo, alias/nombre canónico. Para una vista de equipo combina pagos del equipo y pagos orgánicos cuando el rol lo permite; los agentes no reciben alcance de equipo. Los índices en memoria del snapshot evitan repetir búsquedas por cliente, teléfono o promesa.")
    add_table(doc, ["Consulta", "Dimensiones", "Salida"], [
        ("Recuperación diaria", "Agente × día ISO × semana", "Matriz lunes-domingo, total y detalle."),
        ("Comparativo semanal", "Agente × semana seleccionada", "Matriz de semanas, agregados y exportación."),
        ("Promesas", "Agente × fecha × estado", "Lista personal, gestión y cumplimiento."),
        ("Referencias", "Cliente × teléfono × parentesco", "Resultado de búsqueda y alta manual."),
        ("Monitoreo", "Agente × disposición × periodo", "Métricas operativas y seguimiento."),
    ], widths=[1.65, 2.35, 2.6])
    add_bullets(doc, [
        "Las exportaciones conservan el alcance y los filtros visibles en la pantalla.",
        "La matriz diaria ordena filas por total; los estados activo/inactivo se resuelven contra el directorio vigente.",
        "Los pagos se etiquetan con conceptos como pagado, en espera, sin pago, duplicado o robado cuando las reglas de procesamiento lo determinan.",
    ])

    add_heading(doc, "10. Despliegue y configuración", 1)
    add_para(doc, "El despliegue oficial usa Docker y Render. El Dockerfile compila con el SDK .NET 10, publica el proyecto web, copia data y assets al contenedor y expone el puerto 10000 con el usuario no privilegiado APP_UID. Render ejecuta el health check /health y activa el auto-deploy al cambiar la rama configurada.")
    add_table(doc, ["Elemento", "Configuración implementada"], [
        ("Runtime", ".NET 10 SDK/ASP.NET runtime en imagen multi-stage."),
        ("Puerto", "ASPNETCORE_URLS=http://+:10000."),
        ("Datos", "Data__InputPath=data/input; Data__GeneratedPath=data/generated."),
        ("Secretos", "ConnectionStrings__Ascendra y ASCENDRA_AGENT_CREDENTIALS_JSON fuera del repositorio."),
        ("Seguridad", "Security__AllowLocalPreview=false en producción."),
        ("Health check", "/health."),
        ("Persistencia auxiliar", "Chat en /var/data/ascendra-chat.json y adjuntos en /var/data/ascendra-chat-attachments."),
    ], widths=[1.75, 4.85])
    add_para(doc, "Para una instalación local se define ConnectionStrings__Ascendra y ASCENDRA_AGENT_CREDENTIALS_JSON, se comprueba la base y se arranca el proyecto web. La vista de preview local solo debe habilitarse de forma temporal en entornos de desarrollo.")

    add_heading(doc, "11. Confiabilidad, auditoría y observabilidad", 1)
    add_bullets(doc, [
        "Migraciones aditivas e idempotentes, registradas en application_schema_migrations.",
        "Historial de directorio, credenciales, promesas y asignaciones; las reasignaciones conservan evidencia de movimiento.",
        "Huella de fuentes para evitar repetir un mismo lote y huella especial para procesamiento incremental de pagos.",
        "Pool PostgreSQL limitado a 30 conexiones; compresión Brotli/Gzip y respuestas HTML sin caché para reflejar sesión y permisos.",
        "Retención de chat configurable; lecturas privadas y generales registran marca de leído.",
        "Logs de aplicación en nivel Information y warnings de Microsoft.AspNetCore; /health se usa como señal de disponibilidad.",
    ])

    add_heading(doc, "12. Pruebas y mantenimiento", 1)
    add_para(doc, "La solución cuenta con pruebas de reglas e integración. El conjunto PostgreSQL requiere ASCENDRA_TEST_DATABASE y usa una base temporal para evitar contaminar la operación. Las pruebas locales recomendadas son dotnet test, compilación de la solución y comprobación de las rutas sensibles con cada rol.")
    add_table(doc, ["Área", "Verificación recomendada"], [
        ("Dominio", "Revisar distribución, recálculo, mezcla, anclas y normalización de agentes."),
        ("Persistencia", "Aplicar migraciones desde cero y sobre una base ya actualizada; comprobar índices y vistas vigentes."),
        ("Seguridad", "Probar acceso permitido/denegado por rol, expiración y sustitución de sesión."),
        ("Importación", "Validar hojas, encabezados, duplicados, SHA-256 y filas rechazadas."),
        ("Dashboards", "Comparar matriz diaria/semanal contra datos de origen y exportación filtrada."),
        ("UI", "Revisar legibilidad de vidrio, tema, navegación lateral y Recursos en todos los estilos."),
        ("Despliegue", "Construir Docker, comprobar /health, variables y que assets/data estén presentes."),
    ], widths=[1.55, 5.05])
    add_para(doc, "Para incorporar una nueva funcionalidad se debe extender el modelo de dominio, crear o actualizar el servicio, añadir migración e índices, registrar el permiso, construir una página delgada y cubrir el acceso no autorizado. La implementación debe mantener la trazabilidad de cambios y no duplicar reglas en los componentes visuales.")

    add_heading(doc, "13. Mapa de archivos para mantenimiento", 1)
    add_table(doc, ["Necesidad", "Ubicación"], [
        ("Arranque y DI", "src/Ascendra.Agents.Web/Program.cs"),
        ("Layout y navegación", "src/Ascendra.Agents.Web/Shared/MainLayout.razor"),
        ("Sesión y roles", "src/Ascendra.Agents.Web/Auth/DashboardSession.cs; AgentAuthenticator.cs"),
        ("Páginas operativas", "src/Ascendra.Agents.Web/Pages/*.razor"),
        ("Modelos y reglas", "src/Ascendra.Agents.Domain/Models.cs; Agents.cs; Assignments.cs"),
        ("Permisos", "src/Ascendra.Agents.Domain/OperationalPermissions.cs"),
        ("Schema/migraciones", "src/Ascendra.Agents.Infrastructure/PostgresDatabase.cs; DatabaseMigrations.cs"),
        ("Importadores", "src/Ascendra.Agents.Infrastructure/OperationalWorkbookReader.cs; DataImports.cs"),
        ("Procesamiento", "src/Ascendra.Agents.Infrastructure/OperationalProcessingService.cs"),
        ("Despliegue", "Dockerfile; render.yaml; README.md"),
    ], widths=[2.0, 4.6])

    add_heading(doc, "14. Glosario operativo", 1)
    add_table(doc, ["Término", "Definición"], [
        ("Lote", "Registro de una carga de archivo con procedencia, huella y conteo de filas."),
        ("Ejecución", "Snapshot resultante de procesar fuentes compatibles con una versión de reglas."),
        ("Vista vigente", "Vista SQL que expone solo la ejecución marcada como actual."),
        ("Goteo", "Modo de asignación parcial usado para redistribuir una porción de cartera."),
        ("Recálculo", "Ajuste conservador que mantiene activos y atiende bajas/agentes nuevos."),
        ("Mezcla", "Redistribución completa de cuentas activas entre agentes disponibles."),
        ("Ancla de promesa", "Vínculo de una cuenta con una promesa que debe conservarse durante asignación."),
        ("Cruce", "Relación de datos que conecta cliente, pago, promesa, contacto, agente o disposición."),
    ], widths=[1.65, 4.95])
    add_heading(doc, "15. Cierre", 1)
    add_para(doc, "Ascendra implementa una cadena operacional completa: identidad y permisos, importación controlada, procesamiento versionado, asignación auditable, gestión de promesas, seguimiento y lectura gerencial. La separación por capas, el modelo de snapshots y los historiales de cambio constituyen los principales puntos de control para mantener consistencia mientras crecen la cartera, los agentes y los indicadores.")
    add_para(doc, "La referencia de mantenimiento debe conservar tres principios: una sola fuente operativa en PostgreSQL, reglas de negocio en servicios/dominio y cambios visibles con historial. Cualquier ajuste de permisos, asignación o procesamiento debe probarse con datos de integración antes de publicarse.")

    doc.save(DOCX)
    return DOCX


if __name__ == "__main__":
    print(make_doc())
