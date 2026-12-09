# Thin wrappers; the scripts do the work and need only bash + Docker.
.PHONY: test e2e up down

test:
	bash scripts/test.sh

e2e:
	bash scripts/e2e.sh

up:
	docker compose up -d --build

down:
	docker compose down
