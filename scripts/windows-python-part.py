import glob
import subprocess
import sys

part = int(sys.argv[1]) - 1
files = sorted(glob.glob("tests/test_*.py"))[part::4]
sys.exit(subprocess.call([sys.executable, "-m", "pytest", "-q", "--tb=short", "--durations=8", *files]))
