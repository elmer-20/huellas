"""Lectura acotada de Excel .xlsx sin ejecutar fórmulas ni macros."""
import io
import re
import unicodedata
from collections import Counter
from pathlib import PurePosixPath
from xml.etree import ElementTree as ET
from zipfile import BadZipFile, ZipFile

from fastapi import HTTPException

NS = {"s": "http://schemas.openxmlformats.org/spreadsheetml/2006/main"}


def normalize(value):
    return " ".join(re.findall(r"[A-Z0-9]+", unicodedata.normalize("NFKD", str(value)).encode("ascii", "ignore").decode().upper()))


def same_name(left, right):
    # Tolera apellidos antes/después de nombres y tildes; nunca corrige el DNI.
    return bool(normalize(left)) and Counter(normalize(left).split()) == Counter(normalize(right).split())


def read_xlsx(data: bytes):
    if len(data) > 10 * 1024 * 1024:
        raise HTTPException(413, "El Excel excede 10 MB.")
    try:
        with ZipFile(io.BytesIO(data)) as archive:
            if sum(f.file_size for f in archive.infolist()) > 40 * 1024 * 1024:
                raise ValueError("El contenido del Excel excede el límite permitido.")
            def xml(name):
                raw = archive.read(name)
                if b"<!DOCTYPE" in raw.upper() or b"<!ENTITY" in raw.upper():
                    raise ValueError("XML no permitido.")
                return ET.fromstring(raw)
            shared = []
            if "xl/sharedStrings.xml" in archive.namelist():
                shared = [
                              "".join(t.text or "" for t in si.findall(".//s:t", NS))
                              for si in xml("xl/sharedStrings.xml").findall("s:si", NS)]
            workbook = xml("xl/workbook.xml")
            first = workbook.find("s:sheets/s:sheet", NS)
            if first is None:
                raise ValueError("El Excel no tiene hojas.")
            rid = first.get("{http://schemas.openxmlformats.org/officeDocument/2006/relationships}id")
            rel = next(r for r in xml("xl/_rels/workbook.xml.rels") if r.get("Id") == rid)
            target = rel.get("Target", "")
            path = target.lstrip("/") if target.startswith("/") else str(PurePosixPath("xl") / target)
            if ".." in PurePosixPath(path).parts or not path.startswith("xl/"):
                raise ValueError("Hoja no válida.")
            rows = []
            for row in xml(path).findall("s:sheetData/s:row", NS):
                cells = {}
                for cell in row.findall("s:c", NS):
                    if cell.find("s:f", NS) is not None:
                        raise ValueError(f"Fila {row.get('r')}: reemplace las fórmulas por valores.")
                    address = re.sub(r"[0-9]", "", cell.get("r", ""))
                    value = cell.findtext("s:v", "", NS)
                    if cell.get("t") == "s":
                        value = shared[int(value)]
                    elif cell.get("t") == "inlineStr":
                        value = "".join(t.text or "" for t in cell.findall(".//s:t", NS))
                    cells[address] = str(value).strip()
                if any(cells.values()):
                    rows.append((int(row.get("r", "0")), cells))
                if len(rows) > 20001:
                    raise ValueError("Máximo 20000 postulantes por archivo.")
            if not rows:
                raise ValueError("El archivo está vacío.")
            aliases = {"DNI": "dni", "NOMBRES": "nombres", "NOMBRES COMPLETOS": "nombres",
                       "APELLIDOS Y NOMBRES": "nombres", "PABELLON": "pabellon", "AULA": "aula",
                       "ASIENTO": "asiento", "NRO ASIENTO": "asiento", "NUMERO DE ASIENTO": "asiento",
                       "PROGRAMA": "programa", "PROGRAMA DE ESTUDIOS": "programa"}
            headers = {column: aliases.get(normalize(value)) for column, value in rows[0][1].items()}
            required = {"dni", "pabellon", "aula", "asiento"}
            if not required <= set(headers.values()):
                raise ValueError("Columnas requeridas: DNI, Pabellón, Aula y Asiento. Los nombres se completan desde el padrón por DNI.")
            if len([v for v in headers.values() if v]) != len(set(v for v in headers.values() if v)):
                raise ValueError("Hay encabezados duplicados.")
            return [dict(fila=number, **{name: cells.get(col, "") for col, name in headers.items() if name})
                    for number, cells in rows[1:]]
    except (BadZipFile, ET.ParseError, KeyError, StopIteration, ValueError, IndexError) as exc:
        raise HTTPException(422, f"Excel inválido: {exc}") from exc
