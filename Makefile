.PHONY: dev run build install check clean

dev:
	CELLAR_PORT=8790 CELLAR_NO_BROWSER=1 python3 -I -c "import sys; sys.path.insert(0,'.'); import cellar; cellar.device_watcher=lambda:None; cellar.main()"

run:
	python3 cellar.py

build:
	NO_INSTALL=1 mac/build-app.sh

install:
	BUNDLE_PYTHON=1 mac/build-app.sh

check:
	python3 -c "import ast, glob; [ast.parse(open(f, encoding='utf-8').read(), filename=f) for f in ['cellar.py', 'brand/make_brand.py', 'mac/dmg-settings.py', 'windows/make_icons.py'] + glob.glob('tests/*.py')]"
	@command -v node >/dev/null 2>&1 && node --check tests/e2e.js || true
	@command -v swiftc >/dev/null 2>&1 && swiftc -typecheck -framework Cocoa -framework WebKit -framework ServiceManagement mac/Cellar.swift || true
	@echo "All syntax checks passed."

clean:
	rm -rf __pycache__ tests/__pycache__ dist Cellar.app tests/fakebin/calls.log
	find . -maxdepth 3 -name ".DS_Store" -delete
