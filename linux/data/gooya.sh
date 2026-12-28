#!/bin/sh
PYTHONPATH="/usr/lib/gooya:/usr/lib/gooya/vendor${PYTHONPATH:+:$PYTHONPATH}" exec /usr/bin/python -m gooya "$@"
