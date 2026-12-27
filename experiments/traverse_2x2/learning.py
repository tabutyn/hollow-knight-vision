"""Matched seed offers, rollout checks, and PPO updates for Traverse experiments."""
from common import COURSES, ROOM, SEED, natural, win
from policy import HEADS, np, torch
from stable_baselines3.common.buffers import RolloutBuffer


def pick(logits,rng):
    # One independent, identically seeded stream per lane for all four models.
    a=[]; lp=0.
    for head,u in zip(np.split(logits.astype(np.float64),np.cumsum(HEADS)[:-1]),rng.random(9)):
        p=np.exp(head-head.max());p/=p.sum()
        k=min(int(np.searchsorted(p.cumsum(),u,side='right')),len(p)-1)
        a.append(k);lp+=np.log(p[k])
    return np.array(a,dtype=np.int64),lp


def offers(g):
    if not 0<=g<193:raise ValueError("Paired training seed range exhausted")
    return [dict(seed=101_000+g*3600+slot*1800,actorSeed=40_000_000+g*2+slot,
                 courses=[ROOM] if not slot else [COURSES[g%len(COURSES)],ROOM])
            for slot in range(2)]


def check_episodes(events,mode):
    starts=[s for s in events if s['event']=='start']
    ends=[o for o in events if o['event']=='end']
    if mode=='eval' and (len(starts)!=1 or len(ends)!=1 or not natural(starts[0])):
        raise ValueError('Incomplete exam')
    for s,o in zip(starts,ends,strict=False):
        if (o['episode']!=s['episode'] or o['seed']!=s['seed'] or o['noSave'] is not True
                or o['invincible'] is not False or win(o)!=(o['reason']=='playable-town')):
            raise ValueError('Invalid episode boundary or Town claim')
        o['course']=s['crossing']
    return starts,ends


@torch.no_grad()
def buffer(m,rows):
    n=len(rows[0]['x'])
    b=RolloutBuffer(n,m.observation_space,m.action_space,n_envs=len(rows),device='cpu',
                    gamma=m.gamma,gae_lambda=m.gae_lambda)
    for row in rows:
        x,a,lp=row['x'],row['a'],row['lp']
        if (not all(np.isfinite(z).all() for z in row.values()) or np.abs(x).max()>4
                or (a<0).any() or (a>=np.array(HEADS)).any() or not x.any(1).all()):
            raise ValueError('Invalid policy inputs/actions')
        values,replayed,_=m.policy.evaluate_actions(torch.from_numpy(x),torch.from_numpy(a))
        if not np.allclose(replayed.numpy(),lp,atol=2e-5,rtol=1e-6):
            raise ValueError('Behavior distribution differs from frozen actor')
        row['values']=values.numpy().ravel()
        timeout=row['trunc'] & ~row['done']
        if int(timeout.sum())!=len(row['boot']):raise ValueError('Missing bootstrap')
        if timeout.any():
            row['r'][timeout]+=m.gamma*m.policy.predict_values(torch.from_numpy(row['boot'])).numpy().ravel()
        row['end']=row['done']|row['trunc']
    def stack(key):
        return np.stack([r[key] for r in rows],axis=1)
    b.observations[:]=stack('x')
    b.actions[:]=stack('a')
    b.rewards[:]=stack('r')
    b.episode_starts[0]=1
    b.episode_starts[1:]=stack('end')[:-1]
    b.values[:]=stack('values')
    b.log_probs[:]=stack('lp')
    b.full=True
    tails=torch.from_numpy(np.stack([r['tail'] for r in rows]))
    b.compute_returns_and_advantage(m.policy.predict_values(tails),stack('end')[-1])
    return b


def update(m,b,g):
    # Match minibatch shuffling for all four, with no shared policy or optimizer state.
    np.random.seed(SEED+g)
    torch.manual_seed(SEED+g)
    m.rollout_buffer=b
    m.num_timesteps+=b.buffer_size*b.n_envs
    def steps():
        return max((int(v['step']) for v in m.policy.optimizer.state.values()),default=0)
    before=steps()
    m.train()
    m.policy.set_training_mode(False)
    delta=steps()-before
    if delta<=0 or not all(torch.isfinite(x).all() for x in m.policy.parameters()):
        raise ValueError('Invalid PPO update')
    stats={k:float(v) for k,v in m.logger.name_to_value.items() if k.startswith('train/') and np.isfinite(v)}
    return dict(optimizerSteps=delta,decisions=b.buffer_size*b.n_envs,metrics=stats)
