from code_generation import run_code
from skill_runtime import run_cli


if __name__ == "__main__":
    raise SystemExit(run_cli("generate_code", run_code, "Реализовать спецификации, проверить тесты и создать локальные коммиты.",
                             output=16000, effort="medium", codex_timeout=600))
