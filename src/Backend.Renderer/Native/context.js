(function (send, settings, pid, install) {
    const requests = new Map(), callbacks = new Map(), evaluations = new Set();
    const stringify = JSON.stringify, parse = JSON.parse;
    const emit = (...items) => send(stringify(items));
    let next = 0;
    function encode(value, ancestors = []) {
        if (value == null) return null;
        if (typeof value === 'function') {
            const key = String(++next);
            callbacks.set(key, value);
            return [4, key];
        }
        if (typeof value !== 'object') return value;
        if (value instanceof Date) return [2, String((value.getTime() + 11644473600000) * 1000)];
        if (value instanceof ArrayBuffer) {
            let bytes = '';
            for (const b of new Uint8Array(value)) bytes += String.fromCharCode(b);
            return [3, btoa(bytes)];
        }
        if (ancestors.includes(value)) throw new Error('Cycle found');
        if (ancestors.length >= 64) throw new Error('CEF script result exceeds the nesting limit.');
        const path = [...ancestors, value];
        if (Array.isArray(value)) return [0, ...value.map(v => encode(v, path))];
        const result = [1];
        for (const key of Object.keys(value)) result.push(key, encode(value[key], path));
        return result;
    }
    function decode(value) {
        if (!Array.isArray(value)) return value;
        switch (value[0]) {
            case 0: return value.slice(1).map(decode);
            case 1: {
                const result = {};
                for (let i = 1; i < value.length; i += 2)
                    Object.defineProperty(result, value[i], { value: decode(value[i+1]), enumerable: true, writable: true });
                return result;
            }
            case 2: return new Date(Number(value[1]) / 1000 - 11644473600000);
            case 3: return Uint8Array.from(atob(value[1]), c => c.charCodeAt(0)).buffer;
            default: throw new Error('Unknown IPC type');
        }
    }
    function complete(id, success, result) {
        id = String(id);
        if (!evaluations.delete(id)) return;
        try { emit(4, id, !!success, success ? encode(result) : String(result)); }
        catch (error) { emit(4, id, false, error.message); }
    }
    function dispatch(operation, a, b, args) {
        if (operation === 'post') return emit(15, encode(a));
        if (operation === 'bound') return emit(9, encode(a));
        if (operation === 'cached') return decode(parse(emit(0, operation, a)));
        if (operation === 'has' || operation === 'remove') return emit(0, operation, a);
        return new Promise((resolve, reject) => {
            const id = String(++next);
            requests.set(id, {resolve, operation});
            try {
                if (operation === 'bind') emit(7, id, encode(a));
                else emit(10, id, a, b, encode(args));
            } catch (error) { requests.delete(id); reject(error); }
        });
    }
    function cache(list) {
        for (const item of list) emit(0, 'store', item[0], stringify(encode(item)));
    }
    const [enabled, name, data, ...origins] = parse(settings);
    if (enabled && (!origins.length || origins.some(origin => origin.toLowerCase() === location.origin.toLowerCase()))) {
        const legacy = decode(data);
        cache(legacy);
        const camel = !name || /^[a-z]/.test(name);
        function api(key, lower) {
            const target = { [lower ? 'sendEvalScriptResponse' : 'SendEvalScriptResponse']: complete };
            Object.defineProperty(globalThis, key, {value: target, configurable: true, enumerable: true});
            return target;
        }
        install(api(name || 'cefSharp', camel), name ? null : api('CefSharp', false), dispatch, camel, legacy, pid);
    }
    return (operation, id, value, error) => {
        if (operation === 3) return evaluations.add(id);
        if (operation === 6) return evaluations.delete(id);
        if (operation === 12) return callbacks.delete(id);
        if (operation === 8) {
            const request = requests.get(id);
            if (!request) return;
            requests.delete(id);
            const payload = decode(parse(value));
            if (!error && request.operation === 'bind') cache(payload);
            return request.resolve({success: !error, value: payload});
        }
        if (operation === 11) {
            evaluations.add(id);
            try {
                const [key, args] = parse(value);
                value = callbacks.get(key)(...decode(args));
            } catch (ex) { return complete(id, false, String(ex)); }
        }
        if (error) return complete(id, false, value);
        if (value instanceof Promise) value.then(v => complete(id, true, v), e => complete(id, false, e));
        else if (value !== 'CefSharpDefEvalScriptRes') complete(id, true, value);
    };
})
