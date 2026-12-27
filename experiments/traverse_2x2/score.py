"""Audit checkpoint chains and compute paired differences on physical evaluation outcomes."""
from common import HERE, OUT, CELLS, ROOM, STEPS, BUDGET, HORIZON, read, write, digest, win, natural
from collections import Counter
from pathlib import Path
import argparse
import json
import os
import statistics
import numpy as np

NAMES = dict(zip(CELLS, ('Full · dense', 'Compact · dense', 'Full · split', 'Compact · split')))

def verify_plan(plan):
    clock=read(OUT/'clock.json')
    assert clock['deadline']-clock['start']==clock['seconds']==plan['duration']==BUDGET
    assert plan['cells']==list(CELLS) and plan['steps']==STEPS and plan['horizon']==HORIZON
    assert len(plan['before'])==4 and len(plan['final'])==24
    sources = Path(os.environ.get('TRAVERSE_RECORDED_SOURCE', HERE))
    for name,h in plan['code'].items():
        if Path(name).name != name or digest(sources / name) != h:
            raise ValueError(f"Recorded experiment source does not match: {name}")
    for path,h in plan['game'].items():
        assert digest(Path(path))==h, path
    folder=OUT/'recordings'
    assert digest(folder/'manifest.json')==plan['recordings']
    source=read(folder/'manifest.json')
    samples=source['train']+source['validation']
    assert len({r['episode'] for r in samples})==len(samples)
    assert not {r['actorGeneration'] for r in source['train']} & {r['actorGeneration'] for r in source['validation']}
    for sample in samples:
        assert digest(folder/sample['file'])==sample['sha256']
    panel=plan['before']+plan['final']
    seeds={r['seed'] for r in panel}
    assert len(seeds)==len(panel)==len({r['actorSeed'] for r in panel})
    assert seeds.isdisjoint(r['seed'] for r in samples)
    for c in CELLS:
        bc=read(OUT/'bc'/c/'receipt.json')
        assert bc['manifestSHA256']==plan['recordings'] and bc['init']=='random' and bc['seed']==plan['seed']
        assert bc['epochs']==16 and bc['modelSHA256']==plan['clones'][c]
        for key,split in (('recordedTrain','train'),('recordedValidation','validation')):
            assert bc[key]==sum(t['decisions'] for t in source[split])

def rounds():
    return sorted((OUT/'rounds').glob('[0-9][0-9][0-9][0-9]'))

def summarize(quick=False):
    data=read(OUT/'plan.json')
    progress={c:Counter() for c in CELLS}
    models=data['clones'].copy()
    admitted=rounds()
    clock=read(OUT/'clock.json')
    last=clock['start']
    reserved={o[key] for o in data['before']+data['final'] for key in ('seed','actorSeed')}
    for n,folder in enumerate(admitted,1):
        assert int(folder.name)==n
        a=read(folder/'admission.json')
        assert a['decisionsEach']==2*STEPS and a['g']==n
        assert last<=a['started']<=a['accepted']<=clock['deadline']
        last=a['accepted']
        if quick and n<=len(admitted)-8:continue
        for c in CELLS:
            item=read(folder/c/'receipt.json')
            if not quick:
                assert item['previousSHA256']==models[c]
                assert item['modelSHA256']==digest(folder/c/'model.pt')
            assert item['g']==n and item['cell']==c and item['decisions']==2*STEPS and item['optimizerSteps']>0
            models[c]=item['modelSHA256']
            for j in range(2):
                sub=OUT/'live'/f'{n-1:04d}'/c/str(j)
                r=read(sub/'receipt.json')
                assert r['mode']=='train' and r['modelSHA256']==item['previousSHA256']
                assert r['cell']==c and r['g']==n-1 and r['slot']==j and r['decisions']==STEPS
                if not quick:
                    assert r['rolloutSHA256']==item['inputs'][j]==digest(sub/'rollout.npz')
                    assert r['offer']==read(sub.parents[1]/CELLS[0]/str(j)/'receipt.json')['offer']
                    assert r['offer']['actorSeed'] not in reserved
                    assert reserved.isdisjoint(s['seed'] for s in r['starts'])
                    assert clock['start']<=r['start']<=r['finish']<=a['accepted']
                    assert r['audit']['policyDecisions']==STEPS
                    assert r['audit']['verifiedActionsAndRewards']==STEPS+r['audit'].get('forcedNeutral',0)
                    assert len(r['starts'])-len(r['outcomes']) in (0,1)
                    for s,o in zip(r['starts'],r['outcomes']):
                        assert s['episode']==o['episode'] and s['crossing']==o['course'] and s['seed']==o['seed']
                        assert o['noSave'] is True and o['invincible'] is False
                        if o['course']==ROOM:assert natural(s)
                for o in r['outcomes']:
                    if o['course']==ROOM:
                        assert win(o)==(o['reason']=='playable-town')
                        progress[c][o['reason']]+=1
    return len(admitted),models,progress

def verify_panel(phase,models,g):
    report=read(OUT/(phase+'.json'))
    assert report['g']==g and report['identities']==models
    plan=read(OUT/'plan.json')[phase]
    assert len({x['seed'] for x in plan})==len(plan)==len({x['actorSeed'] for x in plan})
    all_ids=set()
    for c in CELLS:
        for i,(offer,row) in enumerate(zip(plan,report['rows'][c],strict=True)):
            p=OUT/phase/f'{i-i%2:02d}'/c/str(i%2)
            r=read(p/'receipt.json')
            s,=r['starts']
            o,=r['outcomes']
            assert r['cell']==c and r['mode']=='eval' and r['g']==g and r['offer']==offer and r['slot']==i%2
            assert offer['courses']==[ROOM] and row['index']==i and o['course']==ROOM
            assert r['modelSHA256']==models[c] and digest(p/'rollout.npz')==r['rolloutSHA256']
            assert s['episode']==o['episode']==row['episode'] and s['episode'] not in all_ids
            all_ids.add(s['episode'])
            assert natural(s) and o['noSave'] and not o['invincible']
            assert o['seed']==s['seed']==offer['seed']==row['seed'] and row['actorSeed']==offer['actorSeed']
            assert win(o)==row['clear']==(o['reason']=='playable-town')
            assert r['decisions']==o['decisions']==row['decisions']<=HORIZON
            assert all(row[k]==o[k] for k in ('reason','health','damage','ground','closestDoor','milestones'))
            if phase=='before':assert r['finish']<=read(OUT/'clock.json')['start']
            else:assert r['start']>=read(OUT/'freeze.json')['time']
            assert r['audit']['policyDecisions']==r['decisions']
            assert r['audit']['verifiedActionsAndRewards']==r['decisions']+r['audit'].get('forcedNeutral',0)
    return report['rows']

def paired_counts(rows,reference):
    """Direction of changes on the same start, regardless of the aggregate rank."""
    counts=Counter()
    for a,b in zip(rows,reference,strict=True):
        assert (a['seed'],a['actorSeed'])==(b['seed'],b['actorSeed'])
        counts['both' if a['clear'] and b['clear'] else 'gained' if a['clear']
               else 'lost' if b['clear'] else 'neither']+=1
    return {k:counts[k] for k in ('gained','lost','both','neither')}

def training_progress(n,window=10):
    """One matched entrance per accepted round avoids counting partial lane tails."""
    history=[]
    for lo in range(0,n,window):
        hi=min(lo+window,n)
        clears=Counter()
        for g in range(lo,hi):
            pairs=set()
            for c in CELLS:
                r=read(OUT/'live'/f'{g:04d}'/c/'0'/'receipt.json')
                s=r['starts'][0]
                o=r['outcomes'][0]
                assert natural(s) and s['episode']==o['episode'] and s['seed']==r['offer']['seed']
                assert o['course']==ROOM and win(o)==(o['reason']=='playable-town')
                pairs.add((s['seed'],r['offer']['actorSeed']))
                clears[c]+=int(win(o))
            assert len(pairs)==1
        history.append(dict(firstRound=lo+1,lastRound=hi,startsEach=hi-lo,clears=dict(clears)))
    return history

def effects(rows):
    # Each bootstrap draw resamples the same paired set of seeds in every arm.
    a,b,c,d=[np.array([float(t['clear']) for t in rows[k]]) for k in CELLS]
    changes={'compactMinusFull':(b-a+d-c)/2,'splitMinusDense':(c-a+d-b)/2,
             'interaction':(d-c)-(b-a),'compactOnDense':b-a,'compactOnSplit':d-c,
             'splitOnFull':c-a,'splitOnCompact':d-b}
    draws=np.random.default_rng(5157).integers(0,len(a),size=(20000,len(a)))
    return {k:dict(points=round(100*v.mean(),2),
                 paired95=np.round(np.percentile(100*v[draws].mean(1),[2.5,97.5]),2).tolist())
            for k,v in changes.items()}

def status():
    phase=read(OUT/'pulse.json')
    print('State',phase['state'],'last completed rounds',len(rounds()),flush=True)
    n,models,train=summarize(True)
    if (OUT/'before.json').exists():
        print('BC probe',{k:sum(t['clear'] for t in v) for k,v in read(OUT/'before.json')['rows'].items()})
    print('PPO decisions per cell',2*n*STEPS)
    print('Completed natural entrances in last eight training rounds',dict(train))

def report():
    n,models,train=summarize()
    plan=read(OUT/'plan.json')
    verify_plan(plan)
    assert n==read(OUT/'freeze.json')['g']==read(OUT/'shutdown.json')['g']
    assert read(OUT/'freeze.json')['decisionsEach']==n*2*STEPS
    baseline=verify_panel('before',plan['clones'],0)
    final=verify_panel('final',models,n)
    scores={}
    for c in CELLS:
        bc=read(OUT/'bc'/c/'receipt.json')
        assert digest(OUT/'bc'/c/'model.pt')==plan['clones'][c]
        rows=final[c]
        clears=[r for r in rows if r['clear']]
        failures=[r for r in rows if not r['clear']]
        scores[c]=dict(width=bc['inputWidth'],parameters=bc['actorParameters'],nll=bc['validation'][-1]['nll'],
            before=sum(t['clear'] for t in baseline[c]),clears=len(clears),trials=len(rows),
            survivingMasks=[t['health'] for t in clears],medianClearDecisions=statistics.median(
                [t['decisions'] for t in clears]) if clears else None,
            deaths=sum(r['reason']=='death' for r in failures),failures=[r.get('ground') for r in failures],
            failureReasons=dict(Counter(r['reason'] for r in failures)),trainingOutcomes=dict(train[c]),
            grounded60=sum('60' in r['milestones'] for r in rows),
            grounded40=sum('40' in r['milestones'] for r in rows),
            healthy60=sum(r['milestones'].get('60',{}).get('health',0)>=3 for r in rows),
            after60Failures=sum('60' in r['milestones'] for r in failures),
            vsOriginal=paired_counts(rows,final[CELLS[0]]))
    best=max(v['clears'] for v in scores.values())
    leaders=[k for k,v in scores.items() if v['clears']==best]
    out=dict(rounds=n,decisionsEach=n*2*STEPS,leaders=leaders,scores=scores,practice=training_progress(n),
             effects=effects(final),clock=read(OUT/'clock.json'),modelHashes=models,promoted=False)
    write(OUT/'comparison.json',out)
    print(json.dumps(out,indent=2))
    lines=['# Traverse competition', '',
           ('Highest score' if len(leaders)==1 else 'Tied for highest score')+' with **'+str(best)+'/24** clears — '+
           ', '.join(NAMES[k] for k in leaders)+'.','',
           f'{n} synchronized PPO updates, with {2*n*STEPS:,} live decisions per model.',
           '', 'Each model started from random weights, imitated the same successful recordings and trained for six hours in Gymnasium. The primary result counts arrivals in playable Dirtmouth with at least one mask left on 24 matched fresh starts.',
           '', '| Input and network | Inputs | Actor weights and biases | Cloning loss ↓ | Before PPO / 4 | After PPO / 24 | Deaths | Median decisions on clears |',
           '|---|---:|---:|---:|---:|---:|---:|---:|']
    for c,v in scores.items():
        lines.append(f"| {NAMES[c]} | {v['width']} | {v['parameters']:,} | {v['nll']:.3f} | {v['before']} | {v['clears']} | {v['deaths']} | {v['medianClearDecisions'] or '—'} |")
    lines+=['','The four pre-PPO probes used separate seeds. The final panel compares only the four last checkpoints.',
            '', '## What changed on the same starts', '',
            'Gained and lost count individual starts compared with the full input and dense network. Heights count the first grounded observation at or above each threshold. Health is measured at the first crossing of 60.', '',
            '| Model | Gained | Lost | Both cleared | Neither cleared | Reached Y40 | Reached Y60 | Y60 with 3+ masks | Failed after Y60 |',
            '|---|---:|---:|---:|---:|---:|---:|---:|---:|']
    for c,v in scores.items():
        paired=v['vsOriginal']
        lines.append(f"| {NAMES[c]} | {paired['gained']} | {paired['lost']} | {paired['both']} | {paired['neither']} | {v['grounded40']} | {v['grounded60']} | {v['healthy60']} | {v['after60Failures']} |")
    lines+=['', '## Paired clear-rate differences', '',
            '| Contrast | Percentage points | 95% paired bootstrap interval |','|---|---:|---:|']
    labels=['Compact minus full, averaged across networks','Split minus dense, averaged across inputs',
            'How much the compact-input effect changes with the split network','Compact minus full with dense',
            'Compact minus full with split','Split minus dense with full','Split minus dense with compact']
    for title,v in zip(labels,out['effects'].values()):
        lo,hi=v['paired95']
        lines.append(f"| {title} | {v['points']:+.1f} | {lo:+.1f} to {hi:+.1f} |")
    lines+=['','Each interval resamples the same 24 start pairs together across models. It describes start-to-start variation for this one training run. Repeating training with new initializations is needed to estimate training variability.',
            '', '## Progress during practice', '',
            'Each round contributes only the first ordinary entrance in the entrance lane. These starts used the current training actor and went into PPO. They are shown separately from the frozen final exam.',
            '', '| Rounds | '+' | '.join(NAMES.values())+' |', '|---|---:|---:|---:|---:|']
    for row in out['practice']:
        counts=[f"{row['clears'][c]}/{row['startsEach']}" for c in CELLS]
        lines.append(f"| {row['firstRound']}–{row['lastRound']} | "+' | '.join(counts)+' |')
    lines+=['', 'All four models remain experimental. The installed policy is unchanged.']
    (OUT/'comparison.md').write_text('\n'.join(lines)+'\n')

if __name__=='__main__':
    p=argparse.ArgumentParser()
    p.add_argument('--final',action='store_true')
    args=p.parse_args()
    report() if args.final else status()
