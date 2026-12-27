"""Same records, minibatch order, epochs and random initialization seed in all cells."""
from common import CELLS, SEED, OUT, read, write, digest, publish_dir, recording_path, validate_splits
from policy import torch, np, actor, new_model, encode, save, nll, HEADS
import time

EPOCHS=16
def dataset(folder,rows):
    x=np.empty((sum(r['decisions'] for r in rows),828),np.float32)
    y=np.empty((len(x),9),np.int64)
    offset=0
    for r in rows:
        path = recording_path(folder, r)
        length = r['decisions']
        with np.load(path, allow_pickle=False) as data:
            observations, actions = data['obs'], data['actions']
            if (observations.shape != (length, 828) or not np.isfinite(observations).all()
                    or actions.shape != (length, len(HEADS)) or not np.issubdtype(actions.dtype, np.integer)
                    or (actions < 0).any() or (actions >= np.array(HEADS)).any()):
                raise ValueError(f"Invalid demonstration arrays: {path.name}")
            x[offset:offset+length] = observations
            y[offset:offset+length] = actions
        offset+=length
    return torch.from_numpy(x),torch.from_numpy(y)

@torch.no_grad()
def validate(net,x,y):
    out=torch.cat([net(b) for b in x.split(2048)])
    pred=torch.stack([v.argmax(1) for v in out.split(HEADS,dim=1)],dim=1)
    return dict(nll=float(nll(out,y)),accuracy=(pred==y).float().mean(0).tolist())

def main():
    folder=OUT/'recordings'
    manifest=read(folder/'manifest.json')
    validate_splits(manifest)
    x,y=dataset(folder,manifest['train'])
    v,t=dataset(folder,manifest['validation'])
    print('Decisions',len(x),len(v),flush=True)
    for cell in CELLS:
        dest=OUT/'bc'/cell
        if dest.exists():continue
        m=new_model(cell)
        net=actor(m.policy)
        rng=torch.Generator().manual_seed(SEED)
        opt=torch.optim.Adam(net.parameters(),lr=1e-3)
        before=validate(net,encode(v,cell),t)
        history=[]
        start=time.time()
        for epoch in range(EPOCHS):
            for idx in torch.randperm(len(x),generator=rng).split(512):
                opt.zero_grad(set_to_none=True)
                loss=nll(net(encode(x[idx],cell)),y[idx])
                loss.backward()
                torch.nn.utils.clip_grad_norm_(net.parameters(),1.,error_if_nonfinite=True)
                opt.step()
            metrics=validate(net,encode(v,cell),t)
            history.append(metrics)
            print(cell,epoch+1,round(metrics['nll'],5),round(time.time()-start,1),flush=True)
        with publish_dir(dest) as tmp:
            save(m,cell,0,tmp/'model.pt')
            write(tmp/'receipt.json',dict(cell=cell,init='random',seed=SEED,epochs=EPOCHS,
                  recordedTrain=len(x),recordedValidation=len(v),inputWidth=m.observation_space.shape[0],
                  actorParameters=sum(p.numel() for p in net.parameters()),initial=before,validation=history,
                  manifestSHA256=digest(folder/'manifest.json'),modelSHA256=digest(tmp/'model.pt')))
if __name__=='__main__':main()
