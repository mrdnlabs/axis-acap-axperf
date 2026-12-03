#!/usr/bin/python3
import json,os,sys,time
mode=os.environ.get('AXPERF_FAKE_MODE','sleep')
if mode=='overflow':
    print(json.dumps({'intervals':['x'*1024 for _ in range(5000)]}))
elif mode=='stderr':
    print('diagnostic only',file=sys.stderr)
    print('{"end":{"sum_received":{"seconds":1,"bits_per_second":8000000}}}')
else:
    while True:time.sleep(1)
