#define _POSIX_C_SOURCE 200809L
#include "../src/acap/app/iperf_runner.h"
#include <assert.h>
#include <pthread.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>
static ipr_config_t config = {.port=53201,.duration_s=1};
static void pause_ms(int ms) {struct timespec ts={ms/1000,(ms%1000)*1000000L};nanosleep(&ts,NULL);}
static void terminal(ipr_result_t *r,int max_ms)
{
    for(int i=0;i<max_ms;i+=20){ipr_snapshot(r);if(r->state>=IPR_STATE_DONE)return;ipr_result_free(r);pause_ms(20);}
    fprintf(stderr,"timed out waiting for runner\n");abort();
}
static void *start(void *arg)
{
    char id[64];*(int *)arg=ipr_start(&config,id,sizeof(id));return NULL;
}
int main(int argc,char **argv)
{
    assert(argc==2 && ipr_init(argv[1])==0);
    assert(setenv("AXPERF_FAKE_MODE","sleep",1)==0);
    int codes[12];pthread_t callers[12];
    for(int i=0;i<12;i++)assert(pthread_create(&callers[i],NULL,start,&codes[i])==0);
    int accepted=0;for(int i=0;i<12;i++){pthread_join(callers[i],NULL);if(codes[i]==0)accepted++;else assert(codes[i]==-2);}
    assert(accepted==1);puts("PASS: exactly one concurrent start accepted");
    assert(ipr_abort_run("another-run")==-1);
    ipr_result_t metadata;ipr_snapshot_metadata(&metadata);assert(ipr_abort_run(metadata.run_id)==0);
    ipr_result_t result;terminal(&result,3000);assert(result.state==IPR_STATE_ABORTED);ipr_result_free(&result);
    puts("PASS: ownership enforced; immediate abort completes");
    char id[64];
    for(int i=0;i<20;i++){assert(ipr_start(&config,id,sizeof(id))==0);assert(ipr_abort_run(id)==0);terminal(&result,3000);assert(result.state==IPR_STATE_ABORTED);ipr_result_free(&result);}
    puts("PASS: repeated arming cancellation and worker reaping");
    assert(setenv("AXPERF_FAKE_MODE","stderr",1)==0);assert(ipr_start(&config,id,sizeof(id))==0);terminal(&result,5000);
    assert(result.state==IPR_STATE_DONE && result.json && strstr(result.json,"sum_received") && !strstr(result.json,"diagnostic") && strstr(result.stderr_text,"diagnostic"));ipr_result_free(&result);
    puts("PASS: stdout JSON and stderr are separate");
    assert(setenv("AXPERF_FAKE_MODE","overflow",1)==0);assert(ipr_start(&config,id,sizeof(id))==0);terminal(&result,10000);
    assert(result.state==IPR_STATE_ERROR && !result.json && !result.json_len && strstr(result.error,"output limit"));ipr_result_free(&result);
    puts("PASS: oversized child output drained and reported explicitly");
    assert(setenv("AXPERF_FAKE_MODE","sleep",1)==0);assert(ipr_start(&config,id,sizeof(id))==0);terminal(&result,29000);
    assert(result.state==IPR_STATE_ERROR && strstr(result.error,"deadline"));ipr_result_free(&result);
    puts("PASS: hard deadline kills and reaps unresponsive child");
    assert(ipr_start(&config,id,sizeof(id))==0);ipr_shutdown();puts("PASS: shutdown cancels an arming child");
    return 0;
}
