from knowledge import run_process
from skill_runtime import run_cli


if __name__ == "__main__":
    raise SystemExit(run_cli("process_requirements", run_process, "Извлечь и сверить знания из документа или кода."))
