from knowledge import run_reveal
from skill_runtime import run_cli


if __name__ == "__main__":
    raise SystemExit(run_cli("reveal_composite_knowledges", run_reveal, "Найти пробелы на пересечении знаний.", output=5000))
