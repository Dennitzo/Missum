import ast
import re
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
ROOT = HERE.parent.parent


class SupportFilesTests(unittest.TestCase):
    def test_the_app_ships_and_copies_every_module_the_supervisor_imports(self):
        local = {path.stem for path in HERE.glob("*.py")}
        needed, open_modules = set(), ["catalog"]
        while open_modules:
            name = open_modules.pop()
            if name in needed:
                continue
            needed.add(name)
            for node in ast.walk(ast.parse((HERE / f"{name}.py").read_text(encoding="utf-8"))):
                names = [item.name for item in node.names] if isinstance(node, ast.Import) \
                    else [node.module] if isinstance(node, ast.ImportFrom) and node.module else []
                open_modules += [item for item in names if item in local]
        service = (ROOT / "src/Missum.App/Services/NativeModelRuntimeService.cs").read_text(encoding="utf-8-sig")
        project = (ROOT / "src/Missum.App/Missum.App.csproj").read_text(encoding="utf-8-sig")
        copied = set(re.findall(r'"coding", "(\w+)\.py"', service))
        shipped = set(re.findall(r"workers\\coding\\(\w+)\.py", project))
        self.assertLessEqual(needed, copied)
        self.assertLessEqual(needed, shipped)
        # image_runtime.py starts this script from the same support folder.
        self.assertIn('Path.Combine("windows", "manage-image-runtime.ps1")', service)
        self.assertIn(r"Assets\NativeRuntime\windows\manage-image-runtime.ps1", project)


if __name__ == "__main__":
    unittest.main()
