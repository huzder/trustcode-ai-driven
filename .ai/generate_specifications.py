from skill_runtime import run_cli
from specifications import run_specifications


if __name__ == "__main__":
    raise SystemExit(run_cli("generate_specifications", run_specifications,
                             "Собрать контракты и приёмочные сценарии.", output=9000, codex_timeout=600))
